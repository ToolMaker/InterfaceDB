// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

internal readonly record struct LogMigrationRequest(
    string SourceVersion, string ActiveVersion, int BatchSize, bool ContinueOnError);

// The provider owns the two sessions and decides when to checkpoint and verify.
// One bounded batch of native records flows through the regular repository write path.
internal sealed class LogMigrationRunner<TContract>(
    ILogMigration<TContract> engine, IEnvelopeLifecycle<TContract> lifecycle,
    IEnvelopeRepository<TContract> destination, IRecordReader store, RecordProtection<TContract>? protection,
    Func<byte[], string, byte[]> validate)
    where TContract : class, IStoredContract<TContract>
{
    internal async ValueTask<(int Examined, int Migrated, int Present, List<TFailure> Failures)> RunAsync<TRecord, TFailure>(
        IRecordScan<TRecord> source, Func<TRecord, (string Key, byte[] Payload)> unpack,
        LogMigrationRequest options, Func<string, string, TFailure> failure, CancellationToken cancellationToken)
    {
        var failures = new List<TFailure>();
        var pending = new List<TContract>(options.BatchSize);
        var examined = 0;
        var migrated = 0;
        var alreadyPresent = 0;
        await foreach (var item in source.StreamAllAsync(cancellationToken).ConfigureAwait(false))
        {
            // The native record lends its key and payload to the migration.
            var record = unpack(item);
            examined++;
            if (await store.ContainsKeyAsync(record.Key, cancellationToken).ConfigureAwait(false))
            {
                alreadyPresent++;
                continue;
            }

            try
            {
                validate(record.Payload, "Migration source payload");
                if (protection is not null)
                    await protection.VerifyAsync(record.Key, record.Payload, cancellationToken, options.SourceVersion)
                        .ConfigureAwait(false);
                var migrationResult = engine.Migrate(record.Key, options.SourceVersion, record.Payload);
                var migratedContract = migrationResult.Contract;
                var envelope = await lifecycle.WrapAsync(migratedContract).ConfigureAwait(false);
                envelope.EnvelopeCacheKey = record.Key;
                envelope.VersionTag = options.ActiveVersion;
                envelope.Location = record.Key;
                envelope.ImplementationTypeName = migratedContract.GetType().AssemblyQualifiedName
                    ?? migratedContract.GetType().FullName
                    ?? migratedContract.GetType().Name;
                envelope.ExtensionMetadata = migrationResult.ExtensionMetadata;
                EnvelopeWriteCoordinator<TContract>.SetCondition(envelope, new EnvelopeWriteCondition(0,
                    EnvelopeRevisionAction.Import, migrationResult.Revision, ExpectedMissing: true));
                envelope.State = StorageObjectState.Active;
                if (lifecycle is IEnvelopeFieldBinding<TContract> fieldBinding) fieldBinding.BindFields(envelope);
                pending.Add(lifecycle.Unwrap(envelope));
                if (pending.Count == options.BatchSize)
                {
                    _ = await destination.WriteManyAsync(pending, cancellationToken).ConfigureAwait(false);
                    migrated += pending.Count;
                    pending.Clear();
                }
            }
            catch (Exception exception) when (
                options.ContinueOnError && exception is not OperationCanceledException)
            {
                failures.Add(failure(record.Key, exception.Message));
            }
        }

        if (pending.Count > 0)
        {
            _ = await destination.WriteManyAsync(pending, cancellationToken).ConfigureAwait(false);
            migrated += pending.Count;
        }

        return (examined, migrated, alreadyPresent, failures);
    }

    internal static bool IsPathWithin(string candidatePath, string parentPath)
    {
        var candidate = Path.GetFullPath(candidatePath);
        var parent = Path.GetFullPath(parentPath);
        if (string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

}
