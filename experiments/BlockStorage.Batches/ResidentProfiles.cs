// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Resident;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using Profile = InterfaceDB.Development.Benchmarks.Transactions.ProductionGate.TypedTcpComparison.StoreProfile;

namespace InterfaceDB.Development.Experiments.BlockStorage.Batches;

// These comparison settings are opt-in. All use the existing typed workload.
internal static class ResidentProfiles
{
    internal static void Add(IDictionary<string, Profile> profiles)
    {
        const int sixteenMiB = 16 * 1024 * 1024;
        const string tree = "Ordered tree";
        const string blocks = "Block group 16 KiB";
        RegisterLayout("resident", "Fully resident", new());
        RegisterLayout("inline", "Inline up to 512 bytes", new() { PayloadPolicy = new InlinePayloads(512) });

        // Larger existing caches are essential controls. A cold read avoided
        // by preloading can already be a cache hit on all subsequent passes.
        Register("orion-cache-16m", "Orion / 16 MiB cache", tree,
            new OrderedTreeStoreFactory().Journal, new OrderedTreeStoreOptions { CacheBytes = sixteenMiB });
        Register("titan-16k-cache-16m", "Titan / 16 MiB cache", blocks,
            new BlockStoreFactory().Journal, new BlockStoreOptions { BlockSize = 16 * 1024, CacheBytes = sixteenMiB });

        var bounded = new ResidentOptions { MaximumResidentBytes = sixteenMiB };
        Register("resident-orion-nocache", "Resident 16 MiB / Orion without leaf cache", tree,
            ResidentStorage.ForOrderedTree(bounded).Journal, new OrderedTreeStoreOptions { CacheBytes = 0 });
        Register("resident-titan-16k-nocache", "Resident 16 MiB / Titan without page cache", blocks,
            ResidentStorage.ForBlocks(bounded).Journal, new BlockStoreOptions { BlockSize = 16 * 1024, CacheBytes = 0 });
        Register("inline-orion-4k", "Inline up to 4096 bytes / Orion", tree,
            ResidentStorage.ForOrderedTree(bounded with { PayloadPolicy = new InlinePayloads(4096) }).Journal,
            new OrderedTreeStoreOptions());

        void RegisterLayout(string name, string layout, ResidentOptions options)
        {
            Register(name + "-orion", layout + " / Orion", tree, ResidentStorage.ForOrderedTree(options).Journal,
                new OrderedTreeStoreOptions());
            var factory = ResidentStorage.ForBlocks(options).Journal;
            foreach (var kib in new[] { 4, 8, 16 })
            {
                var suffix = kib == 4 ? "" : $"-{kib}k";
                Register(name + "-titan" + suffix, layout + " / Titan", $"Block group {kib} KiB",
                    factory, new BlockStoreOptions { BlockSize = kib * 1024 });
            }
        }

        void Register<TOptions, TRecord>(string name, string engine, string protocol,
            IStorageSessionFactory<TOptions, IDurableWindowedJournal<TRecord, long>> factory, TOptions options)
            => profiles.Add(name, new(engine, protocol, async (path, limits, capacity, _) =>
                await JournaledEncodedEnvelopeStore<TRecord, long>.OpenAsync(factory, path, options, limits,
                    maximumPartitionKeys: capacity, keyIndexFactory: Profile.Index(capacity))));
    }
}
