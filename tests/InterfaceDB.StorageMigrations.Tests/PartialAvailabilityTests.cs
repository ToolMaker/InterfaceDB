// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Migrations;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Storage.Migrations;

public sealed partial class StorageMigrationTests
{
    private static StorageMigrationOptions PartialOptions => TestData.Options with
    { IncompleteBehavior = IncompleteMigrationBehavior.ContinueWithAvailableRecords };

    private sealed class InvalidAdmission(bool duplicate) : IStorageMigrationAdmission
    {
        public ValueTask<IReadOnlyCollection<string>> DeferAsync(IReadOnlyList<string> keys, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyCollection<string>>(duplicate ? [keys[0], keys[0]] : ["not-a-candidate"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Admission_CannotReserveForeignOrDuplicateKeys(bool duplicate)
    {
        using var data = new TestData();
        var files = await SeedAdditionalAsync(data, 2);
        await using var provider = data.Build(PartialOptions, admission: new InvalidAdmission(duplicate));
        var failed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => data.Registered(provider).InitializeAsync().AsTask());
        StringAssert.Contains(failed.Message, "distinct candidate");
        Assert.IsNull(await data.State().ReadAsync(default));
        Assert.IsFalse(Directory.Exists(data.DestinationStore()));
        foreach (var file in files) CollectionAssert.AreEqual(file.Value, await File.ReadAllBytesAsync(file.Key));
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(4)]
    public async Task Receipt_FormatMismatchLeavesReceiptAndSourceIntact(int format)
    {
        using var data = new TestData();
        var files = await SeedAdditionalAsync(data, 2);
        var store = data.State();
        var current = new StorageMigrationState("plan", "digest", 2, 1001, 0, false);
        await store.WriteAsync(current, default);
        var bytes = await File.ReadAllBytesAsync(data.ReceiptPath);
        var wrong = current with { Format = format };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.WriteAsync(wrong, default).AsTask());
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(data.ReceiptPath));

        var unsupported = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(wrong);
        await File.WriteAllBytesAsync(data.ReceiptPath, unsupported);
        await using var provider = data.Build(PartialOptions, admission: new OneAtATime());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => data.Registered(provider).InitializeAsync().AsTask());
        CollectionAssert.AreEqual(unsupported, await File.ReadAllBytesAsync(data.ReceiptPath));
        Assert.IsFalse(Directory.Exists(data.DestinationStore()));
        foreach (var file in files) CollectionAssert.AreEqual(file.Value, await File.ReadAllBytesAsync(file.Key));
    }

    private sealed class OneAtATime : IStorageMigrationAdmission
    {
        public ValueTask<IReadOnlyCollection<string>> DeferAsync(IReadOnlyList<string> keys, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyCollection<string>>(
                keys.Where(k => k.StartsWith("queued-", StringComparison.Ordinal)).Skip(1).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExplicitSameLabel_DistinctPhysicalRecords_SurviveRetirementAndReopen(bool interrupt)
    {
        const string label = "v1_0_0";
        using var data = new TestData();
        var options = TestData.Options with { RunningVersion = label };
        var original = new MigrationRecord { Id = "duplicate", Name = "original", Secret = "example", Score = 42 };
        var positiveRevisions = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var source = data.BuildSource(version: label))
        {
            var writer = source.GetRequiredService<IEnvelopeMetadataRepository<IMigrationRecord>>();
            foreach (var suffix in new byte[] { 5, 9, 17 })
            {
                var key = $"duplicate-{suffix}";
                var record = await writer.SaveWithExtensionMetadataAsync(new MigrationRecord
                {
                    Id = original.Id, Name = original.Name, Secret = original.Secret, Score = original.Score
                }, key, [suffix, 99], new EnvelopeWriteCondition(0, ExpectedMissing: true));
                Assert.AreEqual(label, record.Envelope!.VersionTag);
                positiveRevisions.Add(key, record.Envelope.RevisionTimestampUtcMicroseconds);
            }
        }
        var sourceClock = new FileStorageMigrationRevisionClock(data.SourceRoot, PlatformFilePublication.Instance);
        var clockFloor = await sourceClock.ReadAsync(default);
        Assert.IsTrue(clockFloor >= positiveRevisions.Values.Max());
        var payloads = Directory.GetFiles(data.SourceRoot, "*.mpk", SearchOption.AllDirectories)
            .Append(Path.Combine(data.SourceRoot, ".idb-revision-clock")).ToDictionary(path => path, File.ReadAllBytes);
        Assert.AreEqual(4, payloads.Count);

        if (interrupt)
        {
            await using var first = data.Build(options, label, state: new FailState(data.State(), 2), sourceVersion: label);
            await Assert.ThrowsExactlyAsync<IOException>(() => data.Registered(first).InitializeAsync().AsTask());
            var interrupted = (await data.State().ReadAsync(default))!;
            Assert.IsFalse(interrupted.Completed);
            Assert.AreEqual(label, interrupted.SourceVersion);
            Assert.AreEqual(label, interrupted.TargetVersion);
            Assert.IsEmpty(interrupted.PendingKeys);
        }

        await using (var migrated = data.Build(options, label,
            sourceVersion: label))
        {
            var repository = data.Registered(migrated);
            await repository.InitializeAsync();
            Assert.AreEqual(StorageMigrationPhase.Complete, ((IStorageMigrationProgress)repository).Progress.Phase);
            await AssertRecordsAsync(repository);
        }
        foreach (var payload in payloads)
            CollectionAssert.AreEqual(payload.Value, await File.ReadAllBytesAsync(payload.Key), payload.Key);
        var receipt = (await data.State().ReadAsync(default))!;
        Assert.IsTrue(receipt.Completed && receipt.Retired);
        Assert.AreEqual(label, receipt.SourceVersion);
        Assert.AreEqual(label, receipt.TargetVersion);
        Assert.AreEqual(0, receipt.PendingKeys.Length);

        Directory.Move(data.SourceRoot, data.SourceRoot + "-retired");
        await using var reopened = data.Build(options, label, sourceVersion: label);
        await AssertRecordsAsync(data.Registered(reopened));
        Assert.IsFalse(Directory.Exists(data.SourceRoot), "A retired reopen must not recreate the source.");

        async Task AssertRecordsAsync(IRepository<IMigrationRecord> repository)
        {
            var values = await Collect(repository.QueryManyAsync(_ => true));
            var keyed = values.ToDictionary(record => record.Envelope!.EnvelopeCacheKey, StringComparer.Ordinal);
            CollectionAssert.AreEquivalent(positiveRevisions.Keys.ToArray(), keyed.Keys.ToArray());
            foreach (var record in keyed.Values)
            {
                Assert.IsInstanceOfType<MigrationRecord>(record);
                Assert.AreEqual(label, record.Envelope!.VersionTag);
                Assert.AreEqual(original.Id, record.Id);
                Assert.AreEqual(original.Name, record.Name);
                Assert.AreEqual(original.Secret, record.Secret);
                Assert.AreEqual(original.Score, record.Score);
            }
            foreach (var key in positiveRevisions.Keys)
            {
                var envelope = keyed[key].Envelope!;
                Assert.AreEqual(positiveRevisions[key], envelope.RevisionTimestampUtcMicroseconds);
                CollectionAssert.AreEqual(new byte[] { byte.Parse(key[(key.LastIndexOf('-') + 1)..]), 99 }, envelope.ExtensionMetadata);
            }
        }
    }

    [TestMethod]
    [DataRow("v1_0_0", "1.0.0", "1.0.0", StorageMigrationTrigger.Explicit, null, null)]
    [DataRow("v1_0_0", "v1_0_0", "V1_0_0", StorageMigrationTrigger.Explicit, null, null)]
    [DataRow("v1_0_0", "v1_0_0", "v1_0_0", StorageMigrationTrigger.ContractVersion, null, null)]
    [DataRow("v1_0_0", "v1_0_0", "v1_0_0", StorageMigrationTrigger.Explicit, "1.0.0", null)]
    [DataRow("v1_0_0", "v1_0_0", "v1_0_0", StorageMigrationTrigger.Explicit, null, "1.0.0")]
    [DataRow("1.0.0", "1.0.0", "1.0.0", StorageMigrationTrigger.ContractVersion, "bad-ceiling", null)]
    public async Task LabelsInOrderedMigration_AreRejectedBeforeTransfer(string source, string target, string running,
        StorageMigrationTrigger trigger, string? sourceCeiling, string? targetCeiling)
    {
        using var data = new TestData();
        var options = TestData.Options with
        {
            RunningVersion = running, Trigger = trigger, SourceMaxVersion = sourceCeiling,
            DestinationMaxVersion = targetCeiling
        };
        await using var services = data.Build(options, target, sourceVersion: source);
        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => data.Registered(services).InitializeAsync().AsTask());
        StringAssert.Contains(exception.Message, "must be numeric");
        Assert.IsFalse(File.Exists(data.ReceiptPath));
        Assert.IsFalse(Directory.Exists(data.TargetRoot));
    }

    [TestMethod]
    public void UnchangedTransform_ExactLabelsAndExistingNumericEquivalence_AreSupported()
    {
        var transform = new UnchangedStorageMigrationTransform<IMigrationRecord>();
        var record = new MigrationRecord();
        Assert.AreSame(record, transform.Transform(record, "v1_0_0", "v1_0_0"));
        Assert.AreSame(record, transform.Transform(record, "01.0.0", "1.0.0"));
        Assert.ThrowsExactly<ArgumentException>(() => transform.Transform(record, "v1_0_0", "1.0.0"));
        Assert.ThrowsExactly<InvalidOperationException>(() => transform.Transform(record, "1.0.0", "2.0.0"));
    }

    [TestMethod]
    public async Task DifferentReceiptLabel_RefusesUnorderedReopen()
    {
        const string label = "v1_0_0";
        using var data = new TestData();
        await data.SeedAsync(1, version: label);
        var options = TestData.Options with { RunningVersion = label };
        await using (var migrated = data.Build(options, label, sourceVersion: label))
            await data.Registered(migrated).InitializeAsync();

        var store = data.State();
        await using (var lease = await store.AcquireLeaseAsync(default))
        {
            var completed = (await store.ReadAsync(default))!;
            Assert.IsTrue(completed.Completed);
            await store.WriteAsync(completed with { TargetVersion = "1.0.0" }, default);
        }

        await using var reopened = data.Build(options, label, sourceVersion: label);
        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => data.Registered(reopened).InitializeAsync().AsTask());
        StringAssert.Contains(exception.Message, "Destination version must be numeric");
        Assert.AreEqual("1.0.0", (await store.ReadAsync(default))!.TargetVersion);
    }

    private static async Task<Dictionary<string, byte[]>> SeedAdditionalAsync(TestData data, int count, bool encrypted = false, string version = "1.0.0")
    {
        var directory = Path.Combine(data.SourceRoot, version); Directory.CreateDirectory(directory);
        var files = new Dictionary<string, byte[]>();
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(directory, $"queued-{i}.mpk");
            var envelope = new FileObjectEnvelope<IMigrationRecord>
            {
                EnvelopeCacheKey = $"queued-{i}", VersionTag = version, RevisionTimestampUtcMicroseconds = 1000L + i,
                ObjectInstance = new MigrationRecord { Id = $"queued-{i}", Name = "original", Secret = "secret", Score = i },
                ExtensionMetadata = [8, 9]
            };
            var binary = new BinaryObjectSerializer<IMigrationRecord>();
            var bytes = encrypted ? new EncryptingObjectSerializer<IMigrationRecord>(binary, TestData.Encryptor(1))
                .Serialize(envelope, StorageEncryptionContext.Create(data.Config("old", version), "file", envelope.EnvelopeCacheKey)) : binary.Serialize(envelope);
            await File.WriteAllBytesAsync(path, bytes); files.Add(path, bytes);
        }
        return files;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CurrentRecords_PreserveSourceRevisionsKeysAndMetadata(bool encrypted)
    {
        using var data = new TestData(); var positives = await data.SeedAsync(2, encrypted);
        var files = await SeedAdditionalAsync(data, 3, encrypted);
        await using var provider = data.Build(TestData.Options, encrypted: encrypted);
        var repository = data.Registered(provider);
        var values = await Collect(repository.QueryManyAsync(_ => true));
        Assert.AreEqual(5, values.Count);
        foreach (var positive in positives)
            Assert.AreEqual(positive.Envelope!.RevisionTimestampUtcMicroseconds,
                values.Single(x => x.Id == positive.Id).Envelope!.RevisionTimestampUtcMicroseconds);
        var additional = values.Where(x => x.Id.StartsWith("queued", StringComparison.Ordinal)).ToArray();
        Assert.IsTrue(additional.All(x => x.Envelope!.RevisionTimestampUtcMicroseconds == 1000L + x.Score));
        Assert.AreEqual(3, additional.Select(x => x.Envelope!.RevisionTimestampUtcMicroseconds).Distinct().Count());
        foreach (var value in additional)
        {
            Assert.AreEqual(value.Id, value.Envelope!.EnvelopeCacheKey);
            Assert.AreEqual("secret", value.Secret);
            CollectionAssert.AreEqual(new byte[] { 8, 9 }, value.Envelope.ExtensionMetadata);
        }
        foreach (var file in files) CollectionAssert.AreEqual(file.Value, await File.ReadAllBytesAsync(file.Key));
        Assert.IsTrue((await data.State(encrypted).ReadAsync(default))!.Completed);
        Assert.IsTrue(((IRepositoryDataAvailability)repository).IsDataComplete);
    }

    [TestMethod]
    [DataRow("1.0.0")]
    [DataRow("v1_0_0")]
    public async Task PartialAvailability_AllowsEditsDeletesAddsAndRetainedEdits_PreservesThemAcrossRestart(string version)
    {
        using var data = new TestData();
        await data.SeedAsync(3, version: version);
        await SeedAdditionalAsync(data, 3, version: version);
        var options = PartialOptions with { RunningVersion = version };
        string deletedKey; long additionalRevision;
        await using (var provider = data.Build(options, version, sourceVersion: version, admission: new OneAtATime()))
        {
            var repository = data.Registered(provider); await repository.InitializeAsync();
            var progress = provider.GetRequiredKeyedService<IStorageMigrationProgress<IMigrationRecord>>("messages");
            Assert.AreEqual(new(StorageMigrationPhase.Incomplete, 6, 4, 2), progress.Progress);
            Assert.IsFalse(((IRepositoryDataAvailability)repository).IsDataComplete);
            var records = await Collect(repository.QueryManyAsync(_ => true));
            additionalRevision = records.Single(r => r.Id == "queued-0").Envelope!.RevisionTimestampUtcMicroseconds;
            var deleted = records.Single(r => r.Id == "item-0"); deletedKey = deleted.Envelope!.EnvelopeCacheKey;
            Assert.IsTrue(await repository.DeleteAsync(deleted));
            var edit = records.Single(r => r.Id == "item-1"); edit.Name = "application edit"; await repository.SaveAsync(edit);
            await repository.SaveAsync(new MigrationRecord { Id = "new", Name = "application addition" });
            await using var retained = await ((IRevisionEditingRepository<IMigrationRecord>)repository).BeginEditAsync(
                records.Single(r => r.Id == "item-2").Envelope!.EnvelopeCacheKey);
            retained.Working.Name = "retained edit"; await retained.SaveAsync();
            Assert.ThrowsExactly<InvalidOperationException>(() => RepositoryDataAvailability.RequireComplete(repository));
            Assert.ThrowsExactly<InvalidOperationException>(() => provider.GetRequiredKeyedService<IEnvelopeRepository<IMigrationRecord>>("messages"));
            Assert.IsFalse((await data.State().ReadAsync(default))!.Completed);
        }
        await using (var restarted = data.Build(options, version, sourceVersion: version, admission: new OneAtATime()))
        {
            var repository = data.Registered(restarted); await repository.InitializeAsync();
            Assert.AreEqual(1, ((IStorageMigrationProgress)repository).Progress.PendingRecords);
            var values = await Collect(repository.QueryManyAsync(_ => true));
            Assert.IsFalse(values.Any(x => x.Envelope!.EnvelopeCacheKey == deletedKey));
            Assert.AreEqual("application edit", values.Single(x => x.Id == "item-1").Name);
            Assert.AreEqual("retained edit", values.Single(x => x.Id == "item-2").Name);
            Assert.AreEqual("application addition", values.Single(x => x.Id == "new").Name);
            Assert.AreEqual(additionalRevision, values.Single(x => x.Id == "queued-0").Envelope!.RevisionTimestampUtcMicroseconds);
            await ((IStorageMigrationProgress)repository).RetryAsync();
            Assert.IsTrue(((IRepositoryDataAvailability)repository).IsDataComplete);
            RepositoryDataAvailability.RequireComplete(repository);
            Assert.AreEqual(6, (await Collect(repository.QueryManyAsync(_ => true))).Count);
            Assert.IsTrue((await data.State().ReadAsync(default))!.Completed);
        }
        await using var complete = data.Build(TestData.Options with { RunningVersion = version }, version, sourceVersion: version);
        Assert.AreEqual(6, (await Collect(data.Registered(complete).QueryManyAsync(_ => true))).Count);
    }

    [TestMethod]
    public async Task PendingKeys_RejectExplicitAndFactoryAssignedWrites_BeforeMutation()
    {
        using var data = new TestData(); await SeedAdditionalAsync(data, 2);
        await using var provider = data.Build(PartialOptions, admission: new OneAtATime(), identityFactory: new PendingKeyFactory());
        var repository = data.Registered(provider); await repository.InitializeAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => repository.SaveAsync(new MigrationRecord { Id = "collision" }).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ((IEnvelopeMetadataRepository<IMigrationRecord>)repository)
            .SaveWithExtensionMetadataAsync(new MigrationRecord { Id = "collision" }, "queued-1", null,
                new EnvelopeWriteCondition(0, ExpectedMissing: true)).AsTask());
        Assert.AreEqual(1, (await Collect(repository.QueryManyAsync(_ => true))).Count);
        await ((IStorageMigrationProgress)repository).RetryAsync();
        Assert.AreEqual("original", (await repository.QueryFirstAsync(x => x.Id == "queued-1"))!.Name);
    }

    private sealed class PendingKeyFactory : IEnvelopeStorageIdentityFactory<IMigrationRecord>
    {
        public InterfaceDB.Contracts.StorageObjectCardinality ObjectCardinality => InterfaceDB.Contracts.StorageObjectCardinality.Multiple;
        public void InitEnvelope(IObjectEnvelope<IMigrationRecord> envelope)
        { if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey)) envelope.InitializeStorageKey("queued"); }
    }

    [TestMethod]
    public async Task StrictMode_ReportsPending_ExplicitRetryCompletesWithoutPartialExposure()
    {
        using var data = new TestData(); await SeedAdditionalAsync(data, 2);
        await using var provider = data.Build(TestData.Options, admission: new OneAtATime());
        var repository = data.Registered(provider);
        var error = await Assert.ThrowsExactlyAsync<StorageMigrationIncompleteException>(() => repository.InitializeAsync().AsTask());
        Assert.AreEqual(1, error.PendingRecords);
        Assert.IsFalse((await data.State().ReadAsync(default))!.Completed);
        await ((IStorageMigrationProgress)repository).RetryAsync();
        Assert.AreEqual(2, (await Collect(repository.QueryManyAsync(_ => true))).Count);
    }

    [TestMethod]
    public async Task CrashAfterImport_ReusesSourceRevisionsWithoutReplayingAdmission()
    {
        using var data = new TestData(); await SeedAdditionalAsync(data, 3);
        await using (var first = data.Build(TestData.Options, state: new FailState(data.State(), 2)))
            await Assert.ThrowsExactlyAsync<IOException>(() => data.Registered(first).InitializeAsync().AsTask());
        var before = (await data.State().ReadAsync(default))!;
        Assert.IsEmpty(before.PendingKeys);
        await using var resumed = data.Build(TestData.Options, admission: new RejectAdmissionCalls());
        foreach (var value in await Collect(data.Registered(resumed).QueryManyAsync(_ => true)))
            Assert.AreEqual(1000L + value.Score, value.Envelope!.RevisionTimestampUtcMicroseconds);
    }

    private sealed class RejectAdmissionCalls : IStorageMigrationAdmission
    {
        public ValueTask<IReadOnlyCollection<string>> DeferAsync(IReadOnlyList<string> keys, CancellationToken token)
            => throw new AssertFailedException("Already admitted keys were offered twice.");
    }

    [TestMethod]
    public async Task DeferredImport_RequiresExplicitAdmission()
    {
        using var data = new TestData(); await data.SeedAsync(1); await SeedAdditionalAsync(data, 1);
        var policy = new DeferredImport();
        await using var provider = data.Build(PartialOptions, admission: policy);
        var repository = data.Registered(provider); await repository.InitializeAsync();
        Assert.AreEqual(1, (await Collect(repository.QueryManyAsync(_ => true))).Count);
        policy.Ready = true;
        await ((IStorageMigrationProgress)repository).RetryAsync();
        Assert.IsTrue(((IRepositoryDataAvailability)repository).IsDataComplete);
        Assert.AreEqual(2, (await Collect(repository.QueryManyAsync(_ => true))).Count);
    }

    private sealed class DeferredImport : IStorageMigrationAdmission
    {
        public bool Ready;
        public ValueTask<IReadOnlyCollection<string>> DeferAsync(IReadOnlyList<string> keys, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyCollection<string>>(
                Ready ? [] : keys.Where(key => key.StartsWith("queued-", StringComparison.Ordinal)).ToArray());
    }

    [TestMethod]
    public async Task RetryCommitFailure_PreservesApplicationChangesAndRevisions_AcrossReopen()
    {
        using var data = new TestData(); await data.SeedAsync(1); await SeedAdditionalAsync(data, 2);
        await using (var first = data.Build(PartialOptions, admission: new OneAtATime()))
        {
            var repository = data.Registered(first);
            var value = (await repository.QueryFirstAsync(x => x.Id == "item-0"))!;
            value.Name = "keep edit"; await repository.SaveAsync(value);
        }
        await using (var failing = data.Build(PartialOptions, state: new FailState(data.State(), 2)))
            await Assert.ThrowsExactlyAsync<IOException>(() => data.Registered(failing).InitializeAsync().AsTask());
        Assert.IsEmpty((await data.State().ReadAsync(default))!.PendingKeys);
        await using var recovered = data.Build(TestData.Options, admission: new RejectAdmissionCalls());
        var records = await Collect(data.Registered(recovered).QueryManyAsync(_ => true));
        Assert.AreEqual("keep edit", records.Single(x => x.Id == "item-0").Name);
        foreach (var value in records.Where(x => x.Id.StartsWith("queued", StringComparison.Ordinal)))
            Assert.AreEqual(1000L + value.Score, value.Envelope!.RevisionTimestampUtcMicroseconds);
        var later = await data.Registered(recovered).SaveAsync(new MigrationRecord { Id = "later" });
        Assert.IsTrue(later.Envelope!.RevisionTimestampUtcMicroseconds > records.Max(x => x.Envelope!.RevisionTimestampUtcMicroseconds));
    }

    [TestMethod]
    public async Task ImportRetry_SerializesWithApplicationWrites_WithoutLosingThem()
    {
        using var data = new TestData(); await data.SeedAsync(1); await SeedAdditionalAsync(data, 2);
        var policy = new PausedImport();
        await using var provider = data.Build(PartialOptions, admission: policy);
        var repository = data.Registered(provider); await repository.InitializeAsync();
        var value = (await repository.QueryFirstAsync(x => x.Id == "item-0"))!;
        value.Name = "concurrent application edit";
        var retry = ((IStorageMigrationProgress)repository).RetryAsync().AsTask();
        await policy.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var saving = repository.SaveAsync(value).AsTask();
        Assert.IsFalse(saving.IsCompleted);
        policy.Continue.SetResult();
        await Task.WhenAll(retry, saving).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual("concurrent application edit", (await repository.QueryFirstAsync(x => x.Id == "item-0"))!.Name);
        Assert.IsTrue(((IRepositoryDataAvailability)repository).IsDataComplete);
    }

    private sealed class PausedImport : IStorageMigrationAdmission
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public async ValueTask<IReadOnlyCollection<string>> DeferAsync(IReadOnlyList<string> keys, CancellationToken token)
        {
            if (++_calls == 1) return [keys[^1]];
            Entered.SetResult();
            await Continue.Task.WaitAsync(token);
            return [];
        }
    }

    [TestMethod]
    public async Task IncompleteRepository_CannotStartResilientReconciliation_IndependentStoreStaysWritable()
    {
        using var data = new TestData(); await SeedAdditionalAsync(data, 2);
        await using var provider = data.Build(PartialOptions, admission: new OneAtATime());
        var repository = data.Registered(provider); await repository.InitializeAsync();
        using var otherData = new TestData(); await using var other = otherData.BuildSource(policy: TestData.Policy with
        { DurabilityMode = InterfaceDB.Engine.Storage.StorageDurabilityMode.Durable });
        var independent = other.GetRequiredService<IRepository<IMigrationRecord>>();
        await independent.SaveAsync(new MigrationRecord { Id = "independent" });
        await using var resilient = new ResilientRepository<IMigrationRecord>(repository, independent, new MigrationRecordMapper());
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => resilient.InitializeAsync().AsTask());
        StringAssert.Contains(error.Message, "incomplete");
        await using var peer = new InterfaceDB.Repositories.Peers.PeerReplicatedRepository<IMigrationRecord>(
            (IEnvelopeMetadataRepository<IMigrationRecord>)repository, (IRepositoryNotifications<IMigrationRecord>)repository,
            new MigrationRecordMapper(), null!, null!, new InterfaceDB.Repositories.Peers.FilePeerJournal(Path.Combine(data.Root, "peer-journal")), null!);
        var peerError = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => peer.InitializeAsync().AsTask());
        StringAssert.Contains(peerError.Message, "incomplete");
        Assert.AreEqual(1, (await Collect(independent.QueryManyAsync(_ => true))).Count);
        Assert.AreEqual(1, ((IStorageMigrationProgress)repository).Progress.PendingRecords);
    }

    private sealed class MigrationRecordMapper : IResilientEntityMapper<IMigrationRecord>
    {
        public string GetStorageKey(IMigrationRecord entity) => entity.Id;
        public IMigrationRecord CreateDetachedCopy(IMigrationRecord source)
        { var result = new MigrationRecord(); CopyValues(source, result); return result; }
        public void CopyValues(IMigrationRecord source, IMigrationRecord target)
        { target.Id = source.Id; target.Name = source.Name; target.Secret = source.Secret; target.Score = source.Score; }
    }

    [TestMethod]
    public async Task PendingReceipt_Exceeds64Kb_RoundTrips_AndEnforcesConfiguredBoundBeforeReplacing()
    {
        using var data = new TestData();
        var pending = Enumerable.Range(0, 4000).Select(i => $"pending-record-with-long-key-{i}").ToArray();
        var state = new StorageMigrationState("plan", "digest", pending.Length, 5000, 0, false) { PendingKeys = pending };
        await data.State().WriteAsync(state, default);
        CollectionAssert.AreEqual(pending, (await data.State().ReadAsync(default))!.PendingKeys);
        var original = await File.ReadAllBytesAsync(data.ReceiptPath);
        var small = new FileStorageMigrationStateStore(data.ReceiptPath, "messages", new EncryptionNone(), PlatformFilePublication.Instance, 64 * 1024);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => small.WriteAsync(state, default).AsTask());
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(data.ReceiptPath));
    }
}
