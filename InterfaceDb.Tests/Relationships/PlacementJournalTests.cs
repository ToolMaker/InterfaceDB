// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

[TestClass]
public sealed class PlacementJournalTests
{
    private const string Owner = "customers/people/names";
    private static readonly string Scratch = OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetFullPath(Path.GetTempPath());
    private readonly string _root = Path.Combine(Scratch, "InterfaceDB-PlacementJournal-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (!Directory.Exists(_root)) return;
        if (Path.GetDirectoryName(Path.GetFullPath(_root)) != Path.TrimEndingDirectorySeparator(Scratch)
            || (File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected journal test folder.");
        foreach (var file in Directory.EnumerateFiles(_root))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected linked marker.");
            File.Delete(file);
        }
        Directory.Delete(_root);
    }

    [TestMethod]
    public void LostWriterOrAcknowledgementRequiresVerificationOnReopen()
    {
        long old;
        using (var journal = new PlacementJournal(_root, Owner))
        {
            Assert.IsFalse(journal.Pending);
            old = journal.Capture()!.Value;
            journal.Begin();
            Assert.IsTrue(journal.Pending);
            Assert.IsNull(journal.Capture());
            Assert.IsFalse(journal.Acknowledge(old));
            // Simulate a process that could not confirm the source outcome.
        }
        using (var reopened = new PlacementJournal(_root, Owner))
        {
            Assert.IsTrue(reopened.Pending);
            var stamp = reopened.Capture()!.Value;
            Assert.IsFalse(reopened.Acknowledge(old));
            Assert.IsTrue(reopened.Acknowledge(stamp));
            Assert.IsTrue(reopened.Acknowledge(stamp));
            Assert.IsFalse(reopened.Pending);
        }
        using var clean = new PlacementJournal(_root, Owner);
        Assert.IsFalse(clean.Pending);
    }

    [TestMethod]
    public void AnInterruptedWriteAfterRepeatedAcknowledgementsStillRequiresRecovery()
    {
        using (var journal = new PlacementJournal(_root, Owner))
        {
            for (var i = 0; i < 64; i++)
            {
                journal.Begin();
                journal.End(true);
                Assert.IsTrue(journal.Acknowledge(journal.Capture()!.Value));
                Assert.IsFalse(journal.Pending);
            }
            journal.Begin();
        }
        using var reopened = new PlacementJournal(_root, Owner);
        Assert.IsTrue(reopened.Pending);
    }

    [TestMethod]
    public void AbortedChangesNeverClearAnEarlierOrConcurrentCommit()
    {
        using var journal = new PlacementJournal(_root, Owner);
        journal.Begin();
        journal.Begin();
        journal.End(false);
        Assert.IsTrue(journal.Pending);
        journal.End(false);
        Assert.IsFalse(journal.Pending);
        journal.Begin();
        journal.Begin();
        journal.End(true);
        Assert.IsNull(journal.Capture());
        journal.End(false);
        Assert.IsTrue(journal.Pending);
        var stamp = journal.Capture()!.Value;
        journal.Begin();
        journal.End(false);
        Assert.IsFalse(journal.Acknowledge(stamp));
        Assert.IsTrue(journal.Pending);
        Assert.IsTrue(journal.Acknowledge(journal.Capture()!.Value));
        Assert.IsFalse(journal.Pending);
        Assert.ThrowsExactly<InvalidOperationException>(() => journal.End(false));
    }

    [TestMethod]
    public void ConcurrentWorkIsBoundedAndFencesStaleAcknowledgements()
    {
        using (var journal = new PlacementJournal(_root, Owner))
        {
            var stamp = journal.Capture()!.Value;
            Parallel.For(0, 2048, i =>
            {
                journal.Begin();
                journal.End(i == 0);
            });
            Assert.IsFalse(journal.Acknowledge(stamp));
            Assert.IsTrue(journal.Pending);
        }
        var bytes = File.ReadAllBytes(Directory.EnumerateFiles(_root).Single());
        Assert.IsLessThan(128, bytes.Length);
        Assert.DoesNotContain(Owner, System.Text.Encoding.UTF8.GetString(bytes));
        using var reopened = new PlacementJournal(_root, Owner);
        Assert.IsTrue(reopened.Pending);
    }

    [TestMethod]
    public void DirectoryIsExclusiveAndBoundToTheCorrectPlacement()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new PlacementJournal("relative", Owner).Dispose());
        using (var first = new PlacementJournal(_root, Owner))
        {
            first.Begin();
            first.End(true);
            Assert.ThrowsExactly<IOException>(() => new PlacementJournal(_root, Owner).Dispose());
        }
        Assert.ThrowsExactly<InvalidDataException>(() => new PlacementJournal(_root, "other").Dispose());
        using var restored = new PlacementJournal(_root, Owner);
        Assert.IsTrue(restored.Pending);
    }

    [TestMethod]
    public void InvalidStatusRequestsRepairAndDamagedIdentityIsNeverOverwritten()
    {
        using (var journal = new PlacementJournal(_root, Owner))
            Assert.IsFalse(journal.Pending);
        var marker = Directory.EnumerateFiles(_root).Single();
        var bytes = File.ReadAllBytes(marker);
        bytes[^1] = 0;
        File.WriteAllBytes(marker, bytes);
        using (var reopened = new PlacementJournal(_root, Owner))
            Assert.IsTrue(reopened.Pending);
        bytes[0] ^= 1;
        File.WriteAllBytes(marker, bytes);
        Assert.ThrowsExactly<InvalidDataException>(() => new PlacementJournal(_root, Owner).Dispose());
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(marker));
    }
}
