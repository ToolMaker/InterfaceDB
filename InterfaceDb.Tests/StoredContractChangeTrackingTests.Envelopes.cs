// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Serialization;

namespace InterfaceDB.Development.Tests.Repositories;

public sealed partial class StoredContractChangeTrackingTests
{
    private sealed class Plain : IPerson
    {
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public IObjectEnvelope<IPerson>? Envelope { get; private set; }
        public Plain Copy() => (Plain)MemberwiseClone();
    }

    private sealed class Mutable : IStoredContract<Mutable>
    {
        public IObjectEnvelope<Mutable>? Envelope { get; private set; }
        public void Detach() => Envelope = null;
    }

    private sealed class Redirect : IStoredContract<Redirect>
    {
        public IObjectEnvelope<Redirect>? Envelope { get; private set; }
        IObjectEnvelope<Redirect>? IStoredContract<Redirect>.Envelope => throw new InvalidOperationException();
    }

    private sealed class Nested : IStoredContract<Nested>
    {
        public IObjectEnvelope<Nested>? Envelope { get; private set; }
        internal static class Helper
        {
            internal static void Clear(Nested item) => item.Envelope = null;
        }
    }

    private sealed record RecordCopy : IStoredContract<RecordCopy>
    {
        public IObjectEnvelope<RecordCopy>? Envelope { get; private set; }
    }

    private interface IOther : IStoredContract<IOther> { }
    private sealed class Dual : IPerson, IOther
    {
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public IObjectEnvelope<IPerson>? Envelope { get; private set; }
        IObjectEnvelope<IOther>? IStoredContract<IOther>.Envelope => null;
    }

    private static Plain Ordinary(IObjectEnvelope<IPerson> envelope)
    {
        var person = new Plain { Name = "Ernie" };
        StoredContractEnvelopeAccessor<IPerson>.SetEnvelope(person, envelope);
        envelope.ObjectInstance = person;
        return person;
    }

    private static RepositoryChanges<IPerson> Owner() => new(null!, new ObjectChangeTrackerFactory<IPerson>());

    [TestMethod]
    public void EnvelopeBinding_VerifiesTheActualInterfaceAccessorAndKeepsUnknownGettersLazy()
    {
        Assert.IsTrue(EnvelopeBindingRoute<IPerson>.Supports(new Plain()));
        Assert.IsFalse(EnvelopeBindingRoute<IPerson>.Supports(new Person()));
        Assert.IsFalse(EnvelopeBindingRoute<Mutable>.Supports(new Mutable()));
        Assert.IsFalse(EnvelopeBindingRoute<Redirect>.Supports(new Redirect()));
        Assert.IsFalse(EnvelopeBindingRoute<Nested>.Supports(new Nested()));
        Assert.IsFalse(EnvelopeBindingRoute<RecordCopy>.Supports(new RecordCopy()));
        Assert.IsFalse(EnvelopeBindingRoute<IPerson>.Supports(new Dual()));
        StoredContractChangeTracking.PropertyChanging(new Redirect(), nameof(IPerson.Age));
        Assert.IsNull(StoredContractChangeTracking.Find(new Redirect()));
        var dual = new Dual();
        var envelope = NewEnvelope(false);
        StoredContractEnvelopeAccessor<IPerson>.SetEnvelope(dual, envelope);
        envelope.ObjectInstance = dual;
        Owner().Attach(dual);
        Assert.IsNull(((IChangeBindingSlot)envelope).ChangeBinding);
        Assert.IsNotNull(StoredContractChangeTracking.Find<IPerson>(dual));
        Assert.IsNull(StoredContractChangeTracking.Find<IOther>(dual));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EnvelopeBinding_FollowsOwnerAcrossSharedReplacedAndRestoredShells(bool file)
    {
        var envelope = NewEnvelope(file);
        var person = Owner().Attach(Ordinary(envelope));
        var first = StoredContractChangeTracking.Find<IPerson>(person);
        Assert.IsNotNull(first);
        Assert.AreSame(first, ((IChangeBindingSlot)envelope).ChangeBinding);
        Assert.IsFalse(first.IsChanged);
        var clone = person.Copy();
        Assert.IsNull(StoredContractChangeTracking.Find<IPerson>(clone));
        Owner().Attach(clone);
        Assert.AreNotSame(first, StoredContractChangeTracking.Find<IPerson>(clone));
        person.Age++;
        Assert.IsTrue(first.IsChanged);
        Assert.IsFalse(clone.IsChanged);

        if (!file)
        {
            var shell = ((IScalarEnvelopeCopy<IPerson>)envelope).TryCopyShell();
            Assert.IsNotNull(shell);
            Assert.IsNull(((IChangeBindingSlot)shell).ChangeBinding);
            Assert.IsNull(shell.ObjectInstance);
            Assert.AreSame(first, ((IChangeBindingSlot)envelope).ChangeBinding);
        }

        StoredContractEnvelopeAccessor<IPerson>.SetEnvelope(person, NewEnvelope(file));
        Assert.IsNull(((IChangeBindingSlot)envelope).ChangeBinding);
        Assert.AreSame(first, StoredContractChangeTracking.Find<IPerson>(person));
        var next = new RepositoryChanges<IPerson>(null!, new CustomFactory());
        person.Envelope!.ObjectInstance = person;
        next.Attach(person);
        var second = StoredContractChangeTracking.Find<IPerson>(person);
        Assert.IsNotNull(second);
        Assert.AreNotSame(first, second);
        person.Envelope.ObjectInstance = null;
        person.Envelope.ObjectInstance = person;
        Assert.AreSame(second, StoredContractChangeTracking.Find<IPerson>(person));
        Assert.IsFalse(second.IsChanged);
        StoredContractChangeTracking.PropertyChanging(person, nameof(IPerson.Age));
        Assert.IsTrue(second.IsChanged);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void EnvelopeBinding_WeakAndMetadataOnlyReferencesDoNotRootTheDraft(bool file, bool weak)
    {
        var (retained, draft) = Evict(file, weak);
        for (int i = 0; i < 3 && draft.IsAlive; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.IsFalse(draft.IsAlive);
        Assert.IsNull(((IChangeBindingSlot)retained).ChangeBinding);
        GC.KeepAlive(retained);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (IObjectEnvelope<IPerson>, WeakReference) Evict(bool file, bool weak)
        {
            var envelope = NewEnvelope(file);
            var person = Owner().Attach(Ordinary(envelope));
            if (weak) envelope.ObjectInstanceWeakReference = new(person);
            envelope.ObjectInstance = null;
            Assert.IsNotNull(StoredContractChangeTracking.Find<IPerson>(person));
            return (envelope, new WeakReference(person));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EnvelopeBinding_AStaleFactoryCannotReplaceTheCurrentOwner(bool file)
    {
        var previous = NewEnvelope(file);
        var person = Ordinary(previous);
        var current = NewEnvelope(file);
        var factory = new ReentrantFactory(() =>
        {
            StoredContractEnvelopeAccessor<IPerson>.SetEnvelope(person, current);
            current.ObjectInstance = person;
            Owner().Attach(person);
        });
        new RepositoryChanges<IPerson>(null!, factory).Attach(person);
        var binding = StoredContractChangeTracking.Find<IPerson>(person);
        Assert.IsNotNull(binding);
        Assert.IsFalse(binding.IsChanged);
        Assert.IsNull(((IChangeBindingSlot)previous).ChangeBinding);
        current.ObjectInstance = null;
        Assert.AreSame(binding, StoredContractChangeTracking.Find<IPerson>(person));
    }

    [TestMethod]
    public void EnvelopeBinding_ReflectedAotAccessorsRestoreIndependentScalarArrayAndListValues()
    {
        var item = new ExistingPerson { Name = "before", Photo = [1, 2], Tags = ["untouched"] };
        ReflectedChangeMember<IPerson> Accessor(string name) =>
            new(typeof(ExistingPerson).GetProperty(name)!, false, name == nameof(ExistingPerson.Tags)
                ? typeof(List<string>).GetConstructor(Type.EmptyTypes) : null);
        var tests = new[] { Accessor(nameof(ExistingPerson.Name)), Accessor(nameof(ExistingPerson.Photo)),
            Accessor(nameof(ExistingPerson.Tags)) };
        var baseline = tests.Select(member => member.Capture(item)).ToArray();
        for (int edit = 0; edit < 2; edit++)
        {
            item.Name = "edited";
            item.Photo![0]++;
            item.Tags!.Add("edit");
            for (int i = 0; i < tests.Length; i++)
            {
                Assert.IsTrue(tests[i].Differs(item, baseline[i]));
                tests[i].Restore(item, baseline[i]);
                Assert.IsFalse(tests[i].Differs(item, baseline[i]));
            }
        }
        Assert.AreEqual("before", item.Name);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, item.Photo);
        Assert.AreEqual("untouched", item.Tags!.Single());
    }

    private sealed class ReentrantFactory(Action change) : IObjectChangeTrackerFactory<IPerson>
    {
        public IObjectChangeTracker<IPerson> Create(IObjectChangeContext<IPerson> context)
        {
            change();
            return new ObjectChangeTrackerFactory<IPerson>().Create(context);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EnvelopeBinding_ConcurrentAttachAndEvictionKeepOneReachableOwner(bool file)
    {
        var left = Owner();
        var right = Owner();
        for (int i = 0; i < 128; i++)
        {
            var envelope = NewEnvelope(file);
            var draft = Ordinary(envelope);
            Parallel.Invoke(() => left.Attach(draft), () => right.Attach(draft),
                () => envelope.ObjectInstance = null);
            Assert.IsNull(((IChangeBindingSlot)envelope).ChangeBinding);
            var current = StoredContractChangeTracking.Find<IPerson>(draft);
            Assert.IsNotNull(current);
            envelope.ObjectInstance = draft;
            Assert.AreSame(current, StoredContractChangeTracking.Find<IPerson>(draft));
            draft.Age++;
            Assert.IsTrue(draft.IsChanged);
        }
    }
}
