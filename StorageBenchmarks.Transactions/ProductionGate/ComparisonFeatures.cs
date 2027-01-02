// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

// These switches belong only to disposable benchmark databases. No product option or
// connection setting is populated from the command line of this runner.
internal sealed record ComparisonFeatures
{
    internal const string Usage = "--features=none|all|storage-events,notifications,watchers,maintenance,metrics,traces,encryption";
    public bool StorageEvents { get; init; }
    public bool Notifications { get; init; }
    public bool Watchers { get; init; }
    public bool Maintenance { get; init; }
    public bool Metrics { get; init; }
    public bool Traces { get; init; }
    public bool Encryption { get; init; }

    internal static ComparisonFeatures None { get; } = new();

    internal static ComparisonFeatures Parse(string? value)
    {
        if (value is null || value.Equals("none", StringComparison.OrdinalIgnoreCase)) return None;
        if (value.Equals("all", StringComparison.OrdinalIgnoreCase))
            return new() { StorageEvents = true, Notifications = true, Watchers = true, Maintenance = true,
                Metrics = true, Traces = true, Encryption = true };

        var names = value.Split(',', StringSplitOptions.TrimEntries);
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException("Duplicate entry in --features.");
        var result = None;
        foreach (var name in names)
            result = name.ToLowerInvariant() switch
            {
                "storage-events" => result with { StorageEvents = true },
                "notifications" => result with { Notifications = true },
                "watchers" => result with { Watchers = true },
                "maintenance" => result with { Maintenance = true },
                "metrics" => result with { Metrics = true },
                "traces" => result with { Traces = true },
                "encryption" => result with { Encryption = true },
                _ => throw new ArgumentException(Usage)
            };
        return result;
    }

    internal ComparisonFeatures For(ContractRepositoryType type) => this with
    {
        Watchers = Watchers && type == ContractRepositoryType.FileSystem,
        Maintenance = Maintenance && type is ContractRepositoryType.SegmentCore or ContractRepositoryType.AtlasCore
    };
}

// Validate the entire invocation before creating a database. A misspelled option must
// not produce a successful comparison with a different workload.
internal static class ComparisonArguments
{
    internal static void Validate(string[] args, bool typedTcp = false)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var pair = args[i].Split('=', 2);
            var name = pair[0];
            if (!seen.Add(name)) throw new ArgumentException("Duplicate comparison argument.");
            if (!typedTcp && name.ToLowerInvariant() is "--typed-tcp-comparison" or "--record-access" or "--paired-record-access" or "--server-search" or "--reuse-projected-index" or "--measure-index-build" or "--id-batches" or "--verify-only" or "--auth" or "--page-size" or "--update-width"
                or "--batch-profile" or "--tcp-store")
                throw new ArgumentException("Choose a single comparison mode.");
            if (typedTcp && name.ToLowerInvariant() is not ("--typed-tcp-comparison" or "--record-access" or "--paired-record-access" or "--protobuf" or "--records"
                or "--iterations" or "--output" or "--features" or "--server-search" or "--reuse-projected-index" or "--measure-index-build" or "--id-batches" or "--verify-only" or "--auth" or "--page-size" or "--update-width"
                or "--batch-profile" or "--tcp-store"))
                throw new ArgumentException("Unsupported typed TCP argument.");
            if (name is "--typed-tcp-comparison" or "--record-access" or "--paired-record-access" or "--sql-comparison" or "--reverse" or "--only-interfacedb"
                or "--insert-only" or "--server-search" or "--reuse-projected-index" or "--measure-index-build" or "--id-batches" or "--verify-only"
                or "--include-btdb" or "--include-veloxdb"
                or "--include-sqlserver" or "--include-sqlserver-dapper" or "--sql-bulk-copy"
                or "--queries-only" or "--read-probes" or "--retain-cache-objects" or "--compare-ordinal-strings"
                or "--skip-file" or "--include-atlas" or "--skip-segment" or "--measure-snapshot"
                or "--compare-serializers" or "--protobuf")
            {
                if (pair.Length > 1) throw new ArgumentException($"{name} takes no value.");
                continue;
            }
            if (name.ToLowerInvariant() is not ("--records" or "--iterations" or "--warmup-ms"
                or "--primary-index" or "--read-window-bytes" or "--read-gap-bytes" or "--concurrent-readers"
                or "--insert-batch" or "--concurrent-writers" or "--seed-batch" or "--key-prefixes"
                or "--mutation-limit" or "--cache" or "--output" or "--label" or "--segment-durability"
                or "--query-kind" or "--features" or "--indexes" or "--auth" or "--page-size" or "--update-width"
                or "--batch-profile" or "--tcp-store"))
                throw new ArgumentException("Unknown comparison argument. See ProductionGate/SQL_COMPARISON.md.");
            var value = pair.Length == 2 ? pair[1] : ++i < args.Length ? args[i] : null;
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Missing value for {name}.");
        }
    }
}
