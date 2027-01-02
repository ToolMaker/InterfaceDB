// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed partial class StoredContractChangeTrackingTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IPerson : IStoredContract<IPerson>
    {
        [SearchIndex(SearchIndexMode.Exact)]
        string Name { get; set; }
        int Age { get; set; }
    }

    [TrackedObject]
    public sealed partial class Person : IPerson
    {
        [TrackedProperty] public partial string Name { get; set; } = "";
        [TrackedProperty] public partial int Age { get; set; }
        public IObjectEnvelope<IPerson>? Envelope { get; private set; }
    }

    [TrackedObject]
    public sealed partial class LocalPerson : IPerson
    {
        public string Name { get; set; } = "";
        public int Age { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IObjectEnvelope<IPerson>? Envelope { get; set; }
        public LocalPerson ShallowCopy() => (LocalPerson)MemberwiseClone();
    }

    [TrackedObject]
    private sealed partial class UnknownField : IPerson
    {
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public IObjectEnvelope<IPerson>? Envelope { get; set; }
        private int _other;
        public void Change() => _other++;
    }

    [TestMethod]
    [DataRow(ChangeTrackingMode.Boolean)]
    [DataRow(ChangeTrackingMode.Property)]
    public async Task FullyObservedBinding_FirstEditBeforeAnyStateReadIsRetained(ChangeTrackingMode mode)
    {
        var model = new Person { Name = "before", Age = 19 };
        var envelope = NewEnvelope(false);
        StoredContractEnvelopeAccessor<IPerson>.SetEnvelope(model, envelope);
        envelope.ObjectInstance = model;
        var factory = new ObjectChangeTrackerFactory<IPerson>(mode);
        Assert.IsTrue(((ITrackerDeferral<IPerson>)factory).CanDefer(model));
        Assert.IsFalse(((ITrackerDeferral<IPerson>)factory).CanDefer(new LocalPerson()));
        Assert.IsFalse(((ITrackerDeferral<IPerson>)factory).CanDefer(new UnknownField()));
        Assert.IsFalse(((ITrackerDeferral<IPerson>)new ObjectChangeTrackerFactory<IPerson>(
            ChangeTrackingMode.Snapshot)).CanDefer(model));
        var owner = new RepositoryChanges<IPerson>(null!, factory);
        owner.Attach(model);
        model.Age = 33;
        IPerson edit = model;
        Assert.IsTrue(edit.IsChanged);
        owner.Attach(model);
        Assert.IsTrue(edit.IsChanged);
        if (mode == ChangeTrackingMode.Property)
        {
            Assert.AreSame(model, await edit.RejectChangesAsync());
            Assert.AreEqual(19, model.Age);
            Assert.IsFalse(edit.IsChanged);
        }
    }

    private static IObjectEnvelope<IPerson> NewEnvelope(bool file)
    {
        IObjectEnvelope<IPerson> envelope = file
            ? new FileObjectEnvelope<IPerson> { EnvelopeCacheKey = "a-0", VersionTag = "1.0.0" }
            : new DecodedEnvelope<IPerson> { EnvelopeCacheKey = "a-0" };
        envelope.RevisionTimestampUtcMicroseconds = 5;
        envelope.VersionTag = "1.0.0";
        envelope.State = StorageObjectState.Active;
        return envelope;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void IsChanged_GeneratedSlotFollowsTheObjectAcrossEnvelopeChanges(bool file)
    {
        var envelope = NewEnvelope(file);
        var owner = new RepositoryChanges<IPerson>(null!, new ObjectChangeTrackerFactory<IPerson>());
        var draft = new LocalPerson { Name = "a", Envelope = envelope };
        envelope.ObjectInstance = draft;
        var json = System.Text.Json.JsonSerializer.Serialize(draft);
        owner.Attach(draft);
        var first = StoredContractChangeTracking.Find<IPerson>(draft);
        Assert.IsNotNull(first);
        Assert.IsFalse(first.IsChanged);
        Assert.AreEqual(json, System.Text.Json.JsonSerializer.Serialize(draft));
        var access = default(ChangeTrackingAccess);
        ((IGeneratedChangeTracking)draft).AccessChangeTracking(ref access);
        Assert.AreSame(first, access.Value);

        var other = owner.Attach(new LocalPerson { Envelope = envelope });
        Assert.AreNotSame(first, StoredContractChangeTracking.Find<IPerson>(other));
        draft.Age++;
        Assert.IsTrue(first.IsChanged);
        Assert.IsFalse(other.IsChanged);
        envelope.ObjectInstance = null;
        var next = new RepositoryChanges<IPerson>(null!, new ObjectChangeTrackerFactory<IPerson>());
        next.Attach(draft);
        var second = StoredContractChangeTracking.Find<IPerson>(draft);
        Assert.IsNotNull(second);
        Assert.AreNotSame(first, second);
        Assert.IsFalse(second.IsChanged);
        draft.Envelope = NewEnvelope(file);
        Assert.AreSame(second, StoredContractChangeTracking.Find<IPerson>(draft));
        Assert.IsTrue(draft.IsChanged);
        StoredContractEnvelopeAccessor<IPerson>.SetEnvelope(draft, null);
        Assert.AreSame(second, StoredContractChangeTracking.Find<IPerson>(draft));
    }

    [TestMethod]
    public async Task IsChanged_ClonesCannotSaveOrMutateTheSourceAndScalarLayoutsStillWork()
    {
        Assert.IsTrue(ScalarReadCopies<IPerson>.CanCopy(typeof(LocalPerson)));
        Assert.IsNotNull(ScalarPropertyMap<IPerson>.Bind(typeof(LocalPerson), [nameof(IPerson.Age)]));
        Assert.IsFalse(ScalarReadCopies<IPerson>.CanCopy(typeof(UnknownField)));
        Assert.IsFalse(ChangeMembers<IPerson>.For(new UnknownField()).Complete);
        await using var provider = Open();
        var db = provider.GetRequiredService<IRepository<IPerson>>();
        await db.InitializeAsync();
        var original = (LocalPerson)await db.SaveAsync(new LocalPerson { Name = "a", Age = 11 });
        var clone = original.ShallowCopy();
        clone.Age++;
        Assert.IsNull(StoredContractChangeTracking.Find<IPerson>(clone));
        Assert.IsTrue((await clone.PersistChangesAsync()).HasException);
        Assert.IsFalse(original.IsChanged);
        Assert.AreEqual(11, original.Age);
        CheckCopy(EncryptedStorageFieldProcessor<IPerson>.CloneForStorage(original));
        CheckCopy(EncryptedStorageFieldProcessor<IPerson>.Stage(original, NewEnvelope(true)));
        Assert.IsNotNull(StoredContractChangeTracking.Find<IPerson>(original));
        Assert.IsFalse(((object)new ExistingPerson()) is IGeneratedChangeTracking);

        static void CheckCopy(IPerson value)
        {
            var request = default(ChangeTrackingAccess);
            ((IGeneratedChangeTracking)value).AccessChangeTracking(ref request);
            Assert.IsNull(request.Value, "Staged copies must release the originating object and repository.");
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void IsChanged_AnEnvelopeWithOnlyAWeakTargetDoesNotKeepTheDraftAlive(bool file)
    {
        var (envelope, target) = Release(file);
        for (int i = 0; i < 3 && target.IsAlive; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.IsFalse(target.IsAlive);
        GC.KeepAlive(envelope);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (IObjectEnvelope<IPerson>, WeakReference) Release(bool file)
        {
            var envelope = NewEnvelope(file);
            var item = new LocalPerson { Envelope = envelope };
            envelope.ObjectInstance = item;
            new RepositoryChanges<IPerson>(null!, new ObjectChangeTrackerFactory<IPerson>()).Attach(item);
            envelope.ObjectInstanceWeakReference = new(item);
            envelope.ObjectInstance = null;
            return (envelope, new WeakReference(item));
        }
    }

    public sealed class ExistingPerson : IPerson
    {
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public byte[]? Photo { get; set; }
        public List<string>? Tags { get; set; }
        public IObjectEnvelope<IPerson>? Envelope { get; private set; }
    }

    private sealed class EditContext(IPerson person) : IObjectChangeContext<IPerson>
    {
        public IPerson Entity { get; } = person;
        public ValueTask<IPerson> ReloadAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Checking a local edit must never load a record.");
    }

    private sealed class ExistingTracker : IPerson, System.ComponentModel.IChangeTracking
    {
        public bool IsChanged { get; private set; }
        public void AcceptChanges() => IsChanged = false;
        public string Name { get => field; set { field = value.Trim(); IsChanged = true; } } = "";
        public int Age { get => field; set { field = value; IsChanged = true; } }
        public IObjectEnvelope<IPerson>? Envelope { get; private set; }
    }

    private sealed class LazyPerson : IPerson
    {
        public string Name { get => throw new InvalidOperationException("Unexpected lazy read."); set { } }
        public int Age { get; set; }
        public IObjectEnvelope<IPerson>? Envelope { get; private set; }
    }

    [TestMethod]
    public void IsChanged_DefaultHonorsDotNetTrackingWithoutOverwritingManualSetters()
    {
        var model = new ExistingTracker { Name = "  Ernie  " };
        var tracker = new ObjectChangeTrackerFactory<IPerson>().Create(new EditContext(model));
        tracker.AcceptChanges();
        Assert.IsFalse(tracker.IsChanged);
        Assert.AreEqual("Ernie", model.Name);
        model.Age = 21;
        Assert.IsTrue(tracker.IsChanged);
        tracker.AcceptChanges();
        Assert.IsFalse(model.IsChanged);
    }

    [TestMethod]
    [DataRow(ChangeTrackingMode.Boolean)]
    [DataRow(ChangeTrackingMode.Property)]
    [DataRow(ChangeTrackingMode.Snapshot)]
    public void IsChanged_UnknownGettersStayLazyAndCannotHideAnEdit(ChangeTrackingMode mode)
    {
        var tracker = new ObjectChangeTrackerFactory<IPerson>(mode).Create(new EditContext(new LazyPerson()));
        tracker.AcceptChanges();
        Assert.IsTrue(tracker.IsChanged);
    }

    private static ServiceProvider Open(ChangeTrackingMode? mode = null)
    {
        var services = new ServiceCollection().AddMemoryRepository<IPerson>("people");
        if (mode.HasValue) services.AddObjectChangeTracking<IPerson>(mode.Value, "people");
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [TestMethod]
    public async Task IsChanged_DefaultTracksSettersAndReturnsTheSaveOutcome()
    {
        await using var provider = Open();
        var db = provider.GetRequiredKeyedService<IRepository<IPerson>>("people");
        await db.InitializeAsync();
        IPerson ernie = new Person { Name = "Ernie" };
        Assert.IsTrue(ernie.IsChanged);
        var unbound = await ernie.PersistChangesAsync();
        Assert.IsInstanceOfType<InvalidOperationException>(unbound.Exception);
        Assert.IsFalse(unbound.WasSkipped);
        Assert.AreSame(ernie, unbound.Entity);
        ernie = await db.SaveAsync(ernie);
        var first = ernie.Envelope!.Revision;
        Assert.IsFalse(ernie.IsChanged);
        var clean = await ernie.PersistChangesAsync();
        Assert.IsTrue(clean.WasSkipped);
        Assert.IsFalse(clean.HasException);
        Assert.AreSame(ernie, clean.Entity);

        ernie.Age = 21;
        ernie.Age = 0;
        Assert.IsTrue(ernie.IsChanged, "Boolean tracks assignments, even after a reversion.");
        var reverted = await ernie.PersistChangesAsync();
        Assert.IsTrue(reverted.WasSkipped, reverted.Exception?.ToString());
        Assert.AreEqual(first, reverted.Entity.Envelope!.Revision);
        Assert.IsFalse(ernie.IsChanged, "An acknowledged reversion must also clear the original flag.");
        ernie = reverted.Entity;
        Assert.IsFalse(ernie.IsChanged);

        ernie.Name = "Ernie Gunning";
        var stored = await ernie.PersistChangesAsync();
        Assert.IsTrue(stored.WasStored, stored.Exception?.ToString());
        Assert.IsNull(stored.Exception);
        Assert.IsFalse(stored.Entity.IsChanged);
        Assert.IsFalse(ernie.IsChanged, "The accepted draft received its new revision.");
        Assert.IsTrue((await ernie.PersistChangesAsync()).WasSkipped);
        Assert.IsTrue(stored.Entity.Envelope!.Revision > first);
        var reloaded = (await db.SearchFirstAsync(x => x.Name == "Ernie Gunning"))!;
        Assert.IsFalse(reloaded.IsChanged);
        Assert.IsNull(await db.SearchFirstAsync(x => x.Name == "Ernie"));
    }

    [TestMethod]
    [DataRow(ChangeTrackingMode.Boolean, false)]
    [DataRow(ChangeTrackingMode.Boolean, true)]
    [DataRow(ChangeTrackingMode.Snapshot, false)]
    [DataRow(ChangeTrackingMode.Snapshot, true)]
    [DataRow(ChangeTrackingMode.Property, false)]
    [DataRow(ChangeTrackingMode.Property, true)]
    public async Task IsChanged_RejectRestoresOrReadsExactlyTheOriginalRecord(ChangeTrackingMode mode, bool force)
    {
        await using var provider = Open(mode);
        var db = provider.GetRequiredKeyedService<IRepository<IPerson>>("people");
        await db.InitializeAsync();
        var rows = await db.SaveManyAsync([new Person { Name = "same", Age = 1 }, new Person { Name = "same", Age = 2 }]);
        var id = rows[1].Envelope!.RecordId;
        var edited = (await ((IRecordBatchReader<IPerson>)db).GetByRecordIdsAsync([id]))[0]!;
        edited.Age = 3;
        edited.Age = 4;
        edited.Name = "edited";
        Assert.IsTrue(edited.IsChanged);
        rows[1].Age = 5;
        var latest = await db.SaveAsync(rows[1]);

        var result = await edited.RejectChangesAsync(reloadFromStore: force);
        bool reload = force || mode == ChangeTrackingMode.Boolean;
        Assert.AreEqual(id, result.Envelope!.RecordId);
        Assert.AreEqual(reload ? 5 : 2, result.Age);
        Assert.AreEqual("same", result.Name);
        Assert.AreEqual(reload, result.Envelope.Revision == latest.Envelope!.Revision);
        Assert.IsFalse(result.IsChanged);
        Assert.AreEqual(!reload, ReferenceEquals(edited, result));
        result.Age++;
        Assert.IsTrue(result.IsChanged);
    }

    [TestMethod]
    [DataRow(ChangeTrackingMode.Boolean)]
    [DataRow(ChangeTrackingMode.Snapshot)]
    [DataRow(ChangeTrackingMode.Property)]
    public async Task IsChanged_ExistingModelsKeepMutableAndImplementationOnlyEdits(ChangeTrackingMode mode)
    {
        await using var provider = Open(mode);
        var db = provider.GetRequiredKeyedService<IRepository<IPerson>>("people");
        await db.InitializeAsync();
        var item = (ExistingPerson)await db.SaveAsync(new ExistingPerson { Name = "E", Photo = [1, 2], Tags = ["one"] });
        Assert.IsFalse(item.IsChanged);
        item.Photo![1]++;
        Assert.IsTrue(item.IsChanged);
        item.Photo = [1, 2];
        Assert.IsFalse(item.IsChanged);
        item.Tags![0] = "two";
        Assert.IsTrue(item.IsChanged);
        var rolledBack = (ExistingPerson)await item.RejectChangesAsync();
        Assert.AreEqual("one", rolledBack.Tags![0]);
        Assert.IsFalse(rolledBack.IsChanged);
        rolledBack.Photo = null;
        rolledBack.Tags = [];
        var result = await rolledBack.PersistChangesAsync();
        Assert.IsTrue(result.WasStored, result.Exception?.ToString());
        var saved = (ExistingPerson)result.Entity;
        Assert.IsFalse(saved.IsChanged);
        saved.Photo = [];
        Assert.IsTrue(saved.IsChanged);
        saved.Photo = null;
        saved.Tags = null;
        Assert.IsTrue(saved.IsChanged);
    }

    [TestMethod]
    public async Task IsChanged_FailuresPreserveDraftAndCancellationIsObservable()
    {
        await using var provider = Open();
        var db = provider.GetRequiredKeyedService<IRepository<IPerson>>("people");
        await db.InitializeAsync();
        var first = await db.SaveAsync(new Person { Name = "E" });
        var stale = (await db.SearchFirstAsync(x => x.Name == "E"))!;
        first.Age = 23;
        var latest = await db.SaveAsync(first);
        stale.Age++;
        var pending = stale.PersistChangesAsync().AsTask();
        var rejected = await pending;
        Assert.IsFalse(rejected.WasStored);
        Assert.IsFalse(rejected.WasSkipped);
        Assert.IsTrue(rejected.HasException);
        Assert.IsInstanceOfType<WriteConflictException<IPerson>>(rejected.Exception);
        Assert.IsTrue(stale.IsChanged);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => stale.PersistChangesAsync(cancelled.Token).AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() => stale.RejectChangesAsync(cancelled.Token).AsTask());
        Assert.IsTrue(stale.IsChanged);
        Assert.IsTrue(await db.DeleteAsync(latest));
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(() => stale.RejectChangesAsync().AsTask());
        Assert.IsTrue(stale.IsChanged);
    }

    [TestMethod]
    public async Task IsChanged_LocalSkipDoesNotPretendToValidateRevisionOrHideMetadata()
    {
        await using var provider = Open();
        var db = provider.GetRequiredKeyedService<IRepository<IPerson>>("people");
        await db.InitializeAsync();
        var stored = await db.SaveAsync(new Person { Name = "E" });
        var stale = (await db.SearchFirstAsync(x => x.Name == "E"))!;
        stored.Age++;
        var latest = await db.SaveAsync(stored);
        Assert.IsFalse(latest.IsChanged);
        Assert.IsTrue((await stale.PersistChangesAsync()).WasSkipped);
        await Assert.ThrowsExactlyAsync<WriteConflictException<IPerson>>(() => db.SaveAsync(stale).AsTask());

        latest.Envelope!.ExtensionMetadata = [2, 4];
        Assert.IsTrue(latest.IsChanged);
        var changed = await latest.PersistChangesAsync();
        Assert.IsTrue(changed.WasStored, changed.Exception?.ToString());
        Assert.IsFalse(changed.Entity.IsChanged);
        var again = await changed.Entity.PersistChangesAsync();
        Assert.AreSame(changed.Entity, again.Entity);
        Assert.IsTrue(again.WasSkipped);
        again.Entity.Envelope!.ExtensionMetadata![0]++;
        Assert.IsTrue(again.Entity.IsChanged);
        var original = await again.Entity.RejectChangesAsync();
        CollectionAssert.AreEqual(new byte[] { 2, 4 }, original.Envelope!.ExtensionMetadata);
        Assert.IsFalse(original.IsChanged);
    }

    [TestMethod]
    public async Task IsChanged_ClientFilterSubmitsOnlyEditedItemsInInputOrder()
    {
        await using var provider = Open();
        var db = provider.GetRequiredKeyedService<IRepository<IPerson>>("people");
        await db.InitializeAsync();
        var all = await db.SaveManyAsync(Enumerable.Range(0, 20).Select(i => new Person { Name = $"P{i}" }));
        var before = all.Select(x => x.Envelope!.Revision).ToArray();
        all[3].Age = 30;
        all[11].Age = 55;
        var changed = all.Where(person => person.IsChanged).ToArray();
        Assert.HasCount(2, changed);
        var accepted = await db.SaveManyAsync(changed);
        CollectionAssert.AreEqual(new[] { "P3", "P11" }, accepted.Select(x => x.Name).ToArray());
        Assert.IsTrue(accepted.All(x => !x.IsChanged));
        var keys = all.Select(x => x.Envelope!.RecordId).ToArray();
        var fresh = await ((IRecordBatchReader<IPerson>)db).GetByRecordIdsAsync(keys);
        for (int i = 0; i < all.Count; i++)
        {
            Assert.AreEqual(i is 3 or 11, fresh[i]!.Envelope!.Revision > before[i]);
            Assert.AreEqual(all[i].Age, fresh[i]!.Age);
        }
    }

    [TestMethod]
    public async Task IsChanged_PendingRejectCannotSwallowAnotherEditOrSave()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new CustomFactory { Pause = gate.Task };
        var services = new ServiceCollection().AddMemoryRepository<IPerson>("people");
        services.AddSingleton<IObjectChangeTrackerFactory<IPerson>>(factory);
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<IRepository<IPerson>>();
        await db.InitializeAsync();
        var draft = await db.SaveAsync(new Person { Name = "original" });
        draft.Name = "pending";
        var first = draft.RejectChangesAsync().AsTask();
        try
        {
            Assert.AreEqual(1, factory.Rejections);
            Assert.ThrowsExactly<InvalidOperationException>(() => draft.Name = "overlap");
            var concurrentSave = await draft.PersistChangesAsync();
            Assert.IsInstanceOfType<InvalidOperationException>(concurrentSave.Exception);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => draft.RejectChangesAsync().AsTask());
            Assert.AreEqual("pending", draft.Name);
            Assert.IsTrue(draft.IsChanged);
        }
        finally { gate.TrySetResult(); }
        var restored = await first;
        Assert.AreEqual("original", restored.Name);
        Assert.IsFalse(restored.IsChanged);
    }

    private sealed class CustomFactory : IObjectChangeTrackerFactory<IPerson>
    {
        public int Rejections;
        public Task? Pause { get; init; }
        public IObjectChangeTracker<IPerson> Create(IObjectChangeContext<IPerson> context) => new Tracker(this, context);

        private sealed class Tracker(CustomFactory owner, IObjectChangeContext<IPerson> context) : IObjectChangeTracker<IPerson>
        {
            public bool IsChanged { get; private set; }
            public void MarkChanged() => IsChanged = true;
            public void AcceptChanges() => IsChanged = false;
            public async ValueTask<IPerson> RejectChangesAsync(CancellationToken token = default)
            {
                owner.Rejections++;
                if (owner.Pause is not null) await owner.Pause.WaitAsync(token);
                return await context.ReloadAsync(token);
            }
        }
    }

    [TestMethod]
    public async Task IsChanged_UsesNamedFactoriesAndKeepsTheOriginForIdenticalKeys()
    {
        var custom = new CustomFactory();
        var services = new ServiceCollection().AddMemoryRepository<IPerson>("A").AddMemoryRepository<IPerson>("B");
        services.AddKeyedSingleton<IObjectChangeTrackerFactory<IPerson>>("A", custom);
        await using var provider = services.BuildServiceProvider();
        var left = provider.GetRequiredKeyedService<IRepository<IPerson>>("A");
        var right = provider.GetRequiredKeyedService<IRepository<IPerson>>("B");
        await left.InitializeAsync();
        await right.InitializeAsync();
        var a = await left.SaveAsync(new Person { Name = "left" });
        var b = await right.SaveAsync(new Person { Name = "right" });
        a.Age++;
        Assert.IsTrue(a.IsChanged);
        Assert.IsFalse(b.IsChanged);
        Assert.AreEqual("left", (await a.RejectChangesAsync()).Name);
        Assert.AreEqual("left", (await a.RejectChangesAsync(reloadFromStore: true)).Name);
        Assert.AreEqual("right", (await b.RejectChangesAsync()).Name);
        Assert.AreEqual(1, custom.Rejections);
    }
}
