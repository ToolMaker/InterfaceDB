// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

namespace InterfaceDB.Engine.Storage.SegmentCore;

// Owns validation and reconstruction of the frame sequence at open. This is a
// one-time recovery pass, independent of the live read and commit coordinators.
internal static class SegmentWalRecovery
{
    internal static async ValueTask<WalRecoveryResult> RecoverAsync(
        PrimaryIndexMap primaryIndex,
        StripedObjectLogProbeWriter writer,
        TransactionWalSnapshot walSnapshot,
        IReadOnlyList<StripedObjectLogReplayRecord> replayRecords,
        PrimaryIndexCheckpointState? checkpoint,
        CancellationToken cancellationToken)
    {
        var transactionWatermark = checkpoint?.TransactionWatermark ?? 0;
        if (replayRecords.Count == 0 && walSnapshot.HighestTransactionId <= transactionWatermark)
        {
            return default;
        }

        var mutationMaps = walSnapshot.After(transactionWatermark).ToDictionary(
            static commit => commit.TransactionId,
            static commit => commit.Mutations.ToDictionary(
                static mutation => mutation.Mutation.Key,
                StringComparer.Ordinal));
        // A key may have several equivalent replay frames. Retain only the
        // newest verified location. Ties keep the first, as before.
        var candidates = new Dictionary<(long TransactionId, string Key), StripedObjectLogRecordAddress>();
        var operations = new List<WalReplayOperation>(replayRecords.Count + 16);
        ulong dirtyStripeMask = 0;
        foreach (var item in replayRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expectedStripe = writer.SelectStripe(item.Record.Key);
            if (item.Stripe != expectedStripe)
            {
                throw new ObjectLogCorruptionException(
                    $"Key '{item.Record.Key}' was recovered from stripe {item.Stripe}; expected {expectedStripe}.");
            }

            if (item.Record.TransactionId == 0)
            {
                operations.Add(new WalReplayOperation(
                    item.Stripe,
                    item.Record.Address.Lsn,
                    item.Record.Kind,
                    item.Record.Key,
                    new StripedObjectLogRecordAddress(item.Stripe, item.Record.Address)));
                continue;
            }

            if (!walSnapshot.TryGetCommit(item.Record.TransactionId, out var commit))
            {
                if (item.Record.TransactionId <= walSnapshot.BaseTransactionId)
                {
                    throw new ObjectLogCorruptionException(
                        $"Transaction frame {item.Record.TransactionId:N0} appears after a checkpoint "
                        + $"that recycled the WAL through {walSnapshot.BaseTransactionId:N0}.");
                }

                continue;
            }

            if (item.Record.TransactionId <= transactionWatermark)
            {
                throw new ObjectLogCorruptionException(
                    $"Committed WAL transaction {item.Record.TransactionId:N0} crosses primary-index checkpoint "
                    + $"watermark {transactionWatermark:N0}.");
            }

            if (!mutationMaps[commit.TransactionId].TryGetValue(item.Record.Key, out var expectedMutation)
                || !MatchesWalMutation(writer, item, expectedMutation))
            {
                throw new ObjectLogCorruptionException(
                    $"Derived frame for WAL transaction {item.Record.TransactionId:N0} does not match its mutation set.");
            }

            var key = (item.Record.TransactionId, item.Record.Key);
            if (!candidates.TryGetValue(key, out var prior) || item.Record.Address.Lsn > prior.Address.Lsn)
                candidates[key] = new StripedObjectLogRecordAddress(item.Stripe, item.Record.Address);
        }

        var logicalAddresses = operations
            .Select(static operation => (operation.Stripe, operation.LogicalLsn))
            .ToHashSet();
        if (logicalAddresses.Count != operations.Count)
        {
            throw new ObjectLogCorruptionException("Recovered autocommit frames contain duplicate logical locators.");
        }
        foreach (var commit in walSnapshot.Commits)
        {
            if (commit.TransactionId <= transactionWatermark) continue;
            foreach (var walMutation in commit.Mutations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mutation = walMutation.Mutation;
                var prepared = walMutation.PreparedAddress;
                var expectedStripe = writer.SelectStripe(mutation.Key);
                dirtyStripeMask |= 1UL << expectedStripe;
                if (prepared.Stripe != expectedStripe
                    || prepared.Stripe >= writer.StripeCount
                    || !logicalAddresses.Add((prepared.Stripe, prepared.Address.Lsn)))
                {
                    throw new ObjectLogCorruptionException(
                        $"Mutation WAL transaction {commit.TransactionId:N0} has an invalid prepared locator.");
                }

                if (checkpoint is not null
                    && prepared.Address.Lsn <= checkpoint.Positions[prepared.Stripe].LastLsn)
                {
                    throw new ObjectLogCorruptionException(
                        $"Mutation WAL transaction {commit.TransactionId:N0} is after the checkpoint watermark "
                        + "but its prepared locator is not after the checkpoint position.");
                }

                if (!candidates.TryGetValue((commit.TransactionId, mutation.Key), out var effectiveAddress))
                {
                    effectiveAddress = await writer.AppendDerivedTransactionalAsync(
                        mutation.Kind,
                        mutation.Key,
                        mutation.Payload,
                        commit.TransactionId,
                        cancellationToken).ConfigureAwait(false);
                }

                operations.Add(new WalReplayOperation(
                    prepared.Stripe,
                    prepared.Address.Lsn,
                    mutation.Kind,
                    mutation.Key,
                    effectiveAddress));
            }
        }

        operations.Sort(static (left, right) =>
        {
            var stripeComparison = left.Stripe.CompareTo(right.Stripe);
            return stripeComparison != 0 ? stripeComparison : left.LogicalLsn.CompareTo(right.LogicalLsn);
        });
        foreach (var operation in operations)
        {
            if (operation.Kind == ObjectLogRecordKind.Put)
            {
                primaryIndex[operation.Key] = operation.EffectiveAddress;
            }
            else
            {
                primaryIndex.TryRemove(operation.Key, out _);
            }
        }

        return new WalRecoveryResult(operations.Count, dirtyStripeMask);
    }

    private static bool MatchesWalMutation(
        StripedObjectLogProbeWriter writer,
        StripedObjectLogReplayRecord candidate,
        TransactionWalMutation expected)
    {
        var mutation = expected.Mutation;
        var prepared = expected.PreparedAddress;
        var candidateAddress = candidate.Record.Address;
        return candidate.Stripe == prepared.Stripe
            && candidate.Stripe == writer.SelectStripe(mutation.Key)
            && candidate.Record.Kind == mutation.Kind
            && candidate.Record.DataChecksum == ObjectLogFormat.ComputeDataChecksum(
                mutation.Key,
                mutation.Payload)
            && candidateAddress.Lsn >= prepared.Address.Lsn
            && (candidateAddress.Lsn != prepared.Address.Lsn
                || candidateAddress == prepared.Address);
    }

    private readonly record struct WalReplayOperation(
        int Stripe,
        long LogicalLsn,
        ObjectLogRecordKind Kind,
        string Key,
        StripedObjectLogRecordAddress EffectiveAddress);

    internal readonly record struct WalRecoveryResult(int RecordsReplayed, ulong DirtyStripeMask);
}
