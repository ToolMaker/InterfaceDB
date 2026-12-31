using InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;
using Profile = InterfaceDB.Development.Benchmarks.Transactions.ProductionGate.TypedTcpComparison.StoreProfile;

namespace InterfaceDB.Development.Experiments.BlockStorage.Batches;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Only this local executable references the experimental providers. The workload,
        // login, limits, assertions and actual-path observation live in the shared runner.
        if (!args.Contains("--typed-tcp-comparison") || !Has("--tcp-store") || !Has("--batch-profile"))
        {
            Console.Error.WriteLine("Specify --typed-tcp-comparison --tcp-store=titan|titan-community|orion|resident-titan|inline-titan|resident-orion|inline-orion --batch-profile=grouped|separate|serializer-default.");
            return 2;
        }

        var blocks = new BlockStoreFactory().Journal;
        var tree = new OrderedTreeStoreFactory().Journal;
        var registrations = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["orion"] = new("Orion", "Ordered tree", async (path, limits, capacity, _) =>
                await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(tree,
                    path, new OrderedTreeStoreOptions(), limits, maximumPartitionKeys: capacity,
                    keyIndexFactory: Profile.Index(capacity)))
        };
        foreach (var kib in new[] { 4, 8, 16 })
        {
            string suffix = kib == 4 ? "" : $"-{kib}k";
            registrations.Add("titan" + suffix, Titan(TitanEdition.Full, kib));
            registrations.Add("titan-community" + suffix, Titan(TitanEdition.Community, kib));
        }
        ResidentProfiles.Add(registrations);
        await TypedTcpComparison.RunAsync(args, registrations);
        return 0;

        bool Has(string option) => args.Any(arg => arg == option || arg.StartsWith(option + "=", StringComparison.Ordinal));

        Profile Titan(TitanEdition edition, int kib)
        {
            var options = new BlockStoreOptions { BlockSize = kib * 1024 }.ForEdition(edition);
            return new(edition == TitanEdition.Full ? "Titan" : "Titan Community", $"Block group {kib} KiB",
                async (path, limits, capacity, _) =>
                    await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(blocks,
                        path, options, limits, maximumPartitionKeys: capacity, keyIndexFactory: Profile.Index(capacity)));
        }
    }
}
