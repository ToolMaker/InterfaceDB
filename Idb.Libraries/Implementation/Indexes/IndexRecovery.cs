// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.Metrics;

namespace InterfaceDB.Engine.Indexes;

internal sealed class SelfHealingIndexPolicy : IIndexRecoveryPolicy
{
    internal static readonly SelfHealingIndexPolicy Instance = new();
    public bool ShouldRecover(IndexRecoveryKind kind, int attempt) => attempt == 1;
}

internal static class IndexRecovery
{
    private static readonly Meter Meter = new("InterfaceDB.Indexes");
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("interfacedb.index.recovery.attempts");
    private static readonly Counter<long> Repairs = Meter.CreateCounter<long>("interfacedb.index.recovery.repairs");

    internal static bool TryBegin(SearchIndexServices services, IndexRecoveryKind kind, int attempt = 1)
        => TryBeginWithPolicy(services.RecoveryPolicy, kind, attempt);

    internal static bool TryBeginWithPolicy(IIndexRecoveryPolicy? policy, IndexRecoveryKind kind, int attempt = 1)
    {
        if (attempt != 1 || !(policy ?? SelfHealingIndexPolicy.Instance).ShouldRecover(kind, attempt)) return false;
        Record(Attempts, kind, 1);
        return true;
    }

    internal static void Recovered(IndexRecoveryKind kind, int count = 1) => Record(Repairs, kind, count);

    private static void Record(Counter<long> counter, IndexRecoveryKind kind, int count)
    {
        if (!counter.Enabled || count < 1) return;
        try { counter.Add(count, new KeyValuePair<string, object?>("kind", kind.ToString())); }
        catch (Exception) { /* Observers cannot change the result of a repair. */ }
    }
}
