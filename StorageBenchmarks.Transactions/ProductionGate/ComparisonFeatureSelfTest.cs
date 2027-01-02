// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

// Exercise the command-line boundary and real adapters. No external SQL Server is required.
internal static class ComparisonFeatureSelfTest
{
    public static async Task RunAsync()
    {
        string[] local = ["--sql-comparison", "--cache=MetadataOnly", "--records=128", "--iterations=3",
            "--skip-file", "--mutation-limit=5", "--key-prefixes=8"];
        string[] tcp = ["--typed-tcp-comparison", "--records=128", "--iterations=3"];
        foreach (string[] invalid in new string[][]
        {
            ["--features="], ["--features=none,metrics"], ["--features=notifications,Notifications"],
            ["--features=all", "--features=none"], ["--features", "--indexes=primary"],
            ["--features=auth-off"], ["--features=watchers"], ["--features=maintenance", "--skip-segment"],
            ["--indexes=disabled"], ["--indexes=primary", "--compare-ordinal-strings"], ["--feature=all"],
            ["--sql-bulk-copy"], ["--insert-batch=8192"],
            ["--include-btdb", "--only-interfacedb"], ["--include-veloxdb", "--indexes=primary"],
            ["--include-btdb=false"], ["--include-veloxdb", "--include-veloxdb"],
            ["--insert-only", "--queries-only"], ["--insert-batch=4", "--concurrent-writers=4"],
            ["--include-sqlserver", "--include-sqlserver-dapper", "--insert-batch=512", "--sql-bulk-copy"]
        })
            await RejectAsync([.. local, .. invalid]);
        await RejectAsync([.. tcp, "--include-btdb"]);
        await RejectAsync([.. tcp, "--include-veloxdb"]);
        await RejectAsync([.. tcp, "--features=storage-events"]);
        await RejectAsync([.. tcp, "--indexes=primary"]);
        await RejectAsync([.. tcp, "--features=no-jwt"]);
        await RejectAsync([.. tcp, "--auth=none"]);
        await RejectAsync([.. tcp, "--auth=password", "--auth=jwt"]);
        await RejectAsync([.. tcp, "--page-size=1025"]);
        await RejectAsync([.. local, "--auth=password"]);
        await RejectAsync([.. local, "--page-size=1024"]);
        await RejectAsync([.. tcp, "--record-access=false"]);
        await RejectAsync([.. tcp, "--server-search=false"]);
        await RejectAsync([.. tcp, "--server-search", "--features=encryption"]);
        await RejectAsync([.. tcp, "--server-search", "--paired-record-access"]);
        await RejectAsync([.. local, "--server-search"]);
        await RejectAsync([.. local, "--reuse-projected-index"]);
        await RejectAsync([.. local, "--measure-index-build"]);
        await RejectAsync([.. tcp, "--measure-index-build"]);
        await RejectAsync([.. tcp, "--record-access", "--server-search", "--measure-index-build", "--auth=jwt"]);
        await RejectAsync([.. tcp, "--reuse-projected-index"]);
        await RejectAsync([.. tcp, "--server-search", "--reuse-projected-index"]);
        await RejectAsync([.. tcp, "--server-search", "--record-access", "--reuse-projected-index", "--features=encryption"]);
        await RejectAsync([.. local, "--record-access"]);
        await RejectAsync([.. tcp, "--paired-record-access", "--record-access"]);
        await RejectAsync([.. local, "--paired-record-access"]);
        await RejectAsync([.. tcp, "--sql-comparison"]);
        await RejectAsync([.. local, "--batch-profile=grouped"]);
        await RejectAsync([.. tcp, "--batch-profile=unknown"]);
        await RejectAsync([.. tcp, "--tcp-store=atlas"]);
        await RejectAsync([.. tcp, "--batch-profile=grouped", "--tcp-store=unknown"]);
        foreach (var incompatible in new[] { "--auth=jwt", "--features=encryption", "--record-access",
            "--server-search", "--paired-record-access", "--update-width=2" })
            await RejectAsync([.. tcp, "--batch-profile=grouped", incompatible]);

        var scratch = Directory.CreateDirectory(Path.Combine(OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath(),
            "InterfaceDB-ComparisonChecks-" + Guid.NewGuid().ToString("N")));
        try
        {
            var original = await RunAsync([.. local, "--seed-batch=32"]);
            var peers = await RunAsync([.. local, "--seed-batch=32", "--include-veloxdb",
                "--include-btdb", "--compare-ordinal-strings", "--measure-snapshot"]);
            var peerNames = new[] { "VeloxDB", "BTDB" };
            foreach (var name in peerNames)
            {
                var operations = Shape(peers).Where(row => row.Item1 == name).Select(row => (row.Item2, row.Item3));
                var baseline = Shape(peers).Where(row => row.Item1 == "InterfaceDB SegmentCore").Select(row => (row.Item2, row.Item3));
                Check(operations.Contains(("query-ordinal-prefix", 128)) && operations.SequenceEqual(baseline), name);
            }
            await ObjectComparisonChecks.VerifyAsync(scratch.FullName);
            var none = await RunAsync([.. local, "--seed-batch=32", "--features=none", "--indexes=standard"]);
            Check(Shape(original).SequenceEqual(Shape(none)), "default workload");
            Check(none.GetProperty("RequestedFeatures").EnumerateObject().All(e => !e.Value.GetBoolean()), "disabled defaults");
            Check(none.GetProperty("IndexChecks").EnumerateArray().All(e => e.GetProperty("SecondaryIndexes").GetBoolean()), "standard indexes");
            Check(none.GetProperty("WriteWindows").EnumerateArray().All(e =>
                e.GetProperty("ThroughSubscriberDeliveryMs").ValueKind == JsonValueKind.Null), "no subscriber windows");

            var all = await RunAsync([.. local.Where(v => v != "--skip-file"), "--include-atlas", "--features=all",
                "--indexes=primary", "--compare-serializers", "--seed-batch=32", "--reverse"]);
            Check(all.GetProperty("IndexChecks").GetArrayLength() == 8 &&
                all.GetProperty("IndexChecks").EnumerateArray().All(e => !e.GetProperty("SecondaryIndexes").GetBoolean()), "primary only");
            Check(all.GetProperty("InterfaceDbConfigurations").GetArrayLength() == 6, "local providers and serializers");
            foreach (var config in all.GetProperty("InterfaceDbConfigurations").EnumerateArray())
            {
                var file = config.GetProperty("Engine").GetString() is "InterfaceDB" or "InterfaceDB Protobuf";
                var effective = config.GetProperty("Effective");
                Check(effective.GetProperty("Watchers").GetBoolean() == file && effective.GetProperty("Maintenance").GetBoolean() != file,
                    "provider-specific switches");
                Check(effective.GetProperty("Encryption").GetBoolean() && config.GetProperty("RepositoryOpens").GetInt32() == 4, "encrypted reopen");
                Check(config.GetProperty("WatcherErrors").GetInt32() == 0, "watcher health");
                Check(config.GetProperty("RepositoryEvents").GetRawText() == config.GetProperty("ExpectedEvents").GetRawText(),
                    "full callback values");
                Check(Count(config, "Created") == 129 && Count(config, "Changed") == 6 && Count(config, "Deleted") == 7, "callback counts");
                Check(config.GetProperty("StorageEvents").GetProperty("Stored").GetInt64() >= 135, "physical events");
                Check(config.GetProperty("Telemetry").GetProperty("Operations").GetInt64() > 0 &&
                    config.GetProperty("Telemetry").GetProperty("Traces").GetInt64() > 0, "telemetry");
            }
            foreach (var window in all.GetProperty("WriteWindows").EnumerateArray())
            {
                var observed = window.GetProperty("ThroughSubscriberDeliveryMs");
                var repository = window.GetProperty("Engine").GetString()!.StartsWith("InterfaceDB", StringComparison.Ordinal);
                Check(repository ? observed.GetDouble() >= window.GetProperty("WriterMs").GetDouble()
                    : observed.ValueKind == JsonValueKind.Null, "writer and subscriber timing");
            }

            var physical = await RunAsync([.. local, "--only-interfacedb", "--features=storage-events", "--concurrent-writers=4"]);
            var config1 = physical.GetProperty("InterfaceDbConfigurations")[0];
            Check(Count(config1, "Created") == 0 && config1.GetProperty("StorageEvents").GetProperty("Stored").GetInt32() == 140,
                "physical-only writes");
            var logical = await RunAsync([.. local, "--only-interfacedb", "--features", "notifications", "--insert-only"]);
            var config2 = logical.GetProperty("InterfaceDbConfigurations")[0];
            Check(Count(config2, "Created") == 131 && config2.GetProperty("StorageEvents").GetProperty("Stored").GetInt32() == 0,
                "repository-only writes");
            Check(logical.GetProperty("WriteWindows")[0].GetProperty("Rows").GetInt32() == 128, "unmeasured prelude");
            var large = await RunAsync(["--sql-comparison", "--skip-file", "--only-interfacedb", "--cache=MetadataOnly",
                "--records=1024", "--insert-batch=512", "--features=notifications,metrics"]);
            Check(Count(large.GetProperty("InterfaceDbConfigurations")[0], "Created") == 2560, "wide groups");

            var password = await RunAsync([.. tcp, "--server-search", "--page-size=1024"]);
            Check(password.GetProperty("InsertBatches").ValueKind == JsonValueKind.Null,
                "normal comparison does not instrument inserts");
            foreach (var (store, profile, protobuf, grouped, stable) in new[]
            {
                ("segmentcore", "separate", false, 0, true),
                ("segmentcore-wal", "serializer-default", true, 0, false),
                ("atlas", "grouped", false, 1, true),
                ("atlas-wal", "grouped", true, 1, true)
            })
            {
                string[] run = ["--typed-tcp-comparison", "--records=401", "--auth=password",
                    "--verify-only", $"--tcp-store={store}", $"--batch-profile={profile}"];
                var result = await RunAsync(protobuf ? [.. run, "--protobuf"] : run);
                var batch = result.GetProperty("InsertBatches");
                var calls = batch.GetProperty("Calls").EnumerateArray().ToArray();
                Check(batch.GetProperty("RetainedValues").GetBoolean() == stable
                    && calls.Select(c => c.GetProperty("Rows").GetInt32()).SequenceEqual(new[] { 200, 200, 1 })
                    && calls.Select(c => c.GetProperty("GroupedControlWrites").GetInt32()).SequenceEqual(new[] { grouped, grouped, 0 })
                    && calls.All(c => c.GetProperty("CommitReplies").GetInt32() == 1
                        && c.GetProperty("Milliseconds").ValueKind == JsonValueKind.Null),
                    $"observed batch mode {store} {profile}");
            }
            Check(password.GetProperty("Authentication").GetString() == "password"
                && password.GetProperty("DataPolicy").GetString() == "shared"
                && password.GetProperty("PageSize").GetInt32() == 1024
                && password.GetProperty("InitialPasswordRequests").GetInt32() > 0
                && password.GetProperty("PasswordRequestsDuringWarmIdReads").GetInt32() == 0
                && password.GetProperty("OtherSubjectRecords").ValueKind == JsonValueKind.Null, "connection-bound password login");
            var indexed = await RunAsync([.. tcp, "--record-access", "--server-search", "--reuse-projected-index", "--measure-index-build", "--features=none"]);
            Check(indexed.GetProperty("ReuseStableProjectedIndexes").GetBoolean()
                && indexed.GetProperty("HostProjectedIndexRowsAfterUpdates").GetInt64() == 1
                && indexed.GetProperty("IndexRebuildMs").GetArrayLength() == 3
                && indexed.GetProperty("PasswordRequestsDuringRebuilds").GetInt32() == 0
                && indexed.GetProperty("HostProjectedIndexRowsIncludingWarmup").EnumerateObject()
                    .Sum(p => p.Value.GetInt64()) == 128, "one index population for a stable projection");
            tcp = [.. tcp, "--auth=jwt"];
            foreach (var projected in new[] { false, true })
            foreach (var enabled in new[] { false, true })
            {
                string[] mode = projected ? [.. tcp, "--record-access"] : tcp;
                var result = await RunAsync(enabled ? [.. mode, "--protobuf", "--features=all"] : [.. mode, "--features=none"]);
                Check(result.GetProperty("RecordAccess").GetBoolean() == projected, "record projection");
                Check(result.GetProperty("OtherSubjectRecords").GetInt32() == 0, "remote subject isolation");
                Check(result.GetProperty("RegistrationHints").GetInt32() == (enabled ? 1 : 0)
                    && (result.GetProperty("ChangeHints").GetInt32() > 0) == enabled, "separate registration and change hints");
            }
            var pair = await RunAsync([.. tcp, "--paired-record-access"]);
            var opaque = pair.GetProperty("Opaque");
            var detailed = pair.GetProperty("Protected");
            Check(!opaque.GetProperty("RecordAccess").GetBoolean() && detailed.GetProperty("RecordAccess").GetBoolean()
                && Shape(opaque).SequenceEqual(Shape(detailed)) && Shape(opaque).Count() == 8, "paired record workload");
        }
        finally { scratch.Delete(); }
        Console.WriteLine("Comparison feature checks passed.");

        async Task<JsonElement> RunAsync(string[] arguments)
        {
            var path = Path.Combine(scratch.FullName, "check.json");
            try
            {
                await InvokeAsync([.. arguments, "--output=" + path]);
                using var result = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                Check(result.RootElement.GetProperty("Passed").GetBoolean(), "comparison result");
                return result.RootElement.Clone();
            }
            finally { File.Delete(path); }
        }
    }

    private static IEnumerable<(string?, string?, int)> Shape(JsonElement result)
        => result.GetProperty("Metrics").EnumerateArray().Select(m =>
            (m.GetProperty("Engine").GetString(), m.GetProperty("Operation").GetString(), m.GetProperty("ResultCount").GetInt32()));

    private static int Count(JsonElement config, string name)
        => config.GetProperty("RepositoryEvents").GetProperty(name).GetProperty("Count").GetInt32();

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidDataException($"Comparison self-test failed for {label}.");
    }

    private static Task InvokeAsync(string[] args) => args[0] == "--typed-tcp-comparison"
        ? TypedTcpComparison.RunAsync(args) : RepositorySqlComparison.RunAsync(args);

    private static async Task RejectAsync(string[] args)
    {
        try { await InvokeAsync(args); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Invalid comparison options were accepted.");
    }
}
