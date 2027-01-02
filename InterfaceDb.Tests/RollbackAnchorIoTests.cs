// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Files.Transfers;
using InterfaceDB.Security.Encryption;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class RollbackAnchorIoTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("idb-witness-");
    private static readonly RecordFingerprint Missing = new(new string('A', 64), null);
    private static readonly RecordFingerprint Saved = Missing with { PayloadDigest = new string('B', 64) };

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    private string Witness => Path.Combine(_root.FullName, "anchor");

    [TestMethod]
    public void ExistingSharedReaderDoesNotPreventVerification()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var anchor = FileRecordRollbackAnchor.Create(Witness);
        anchor.Commit([new(Missing, Saved.PayloadDigest)]);
        anchor.Verify(Saved);
        using var other = File.Open(Witness, FileMode.Open, FileAccess.Read, FileShare.Read);
        anchor.Verify(Saved);
        Assert.Throws<RecordRollbackException>(() => anchor.Verify(Missing));
    }

    [TestMethod]
    public void ChangingParentWithSameWitnessFileIsRejected()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var original = _root.CreateSubdirectory("trusted").FullName;
        var path = Path.Combine(original, "anchor");
        var anchor = FileRecordRollbackAnchor.Create(path);
        anchor.Verify(Missing);
        var moved = Path.Combine(_root.FullName, "old");
        Directory.Move(original, moved);
        Directory.CreateDirectory(original);
        File.Move(Path.Combine(moved, "anchor"), path);
        Assert.Throws<RecordRollbackException>(() => anchor.Verify(Missing));
        Assert.Throws<RecordRollbackException>(() => anchor.Commit([new(Missing, Saved.PayloadDigest)]));
    }

    [TestMethod]
    public async Task ExclusiveHolderDoesNotBlockTheCallerAndCancellationDoesNotPoisonTheWitness()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var anchor = FileRecordRollbackAnchor.Create(Witness);
        using (File.Open(Witness, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var cancel = new CancellationTokenSource())
        {
            var pending = anchor.VerifyAsync(Missing, cancel.Token).AsTask();
            Assert.IsFalse(pending.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        }
        await anchor.VerifyAsync(Missing);
    }

    [TestMethod]
    public async Task SharedLeaseBlocksCommitAndAWaitingReaderSeesThePublishedValue()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var anchor = FileRecordRollbackAnchor.Create(Witness);
        var other = FileRecordRollbackAnchor.Open(Witness);
        Task commit;
        Task read;
        using (File.Open(Witness, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            commit = anchor.CommitAsync([new(Missing, Saved.PayloadDigest)]).AsTask();
            Assert.IsFalse(commit.IsCompleted);
            await other.VerifyAsync(Missing);
            read = anchor.VerifyAsync(Saved).AsTask();
            Assert.IsFalse(read.IsCompleted);
        }
        await Task.WhenAll(read, commit).WaitAsync(TimeSpan.FromSeconds(10));
        await other.VerifyAsync(Saved);
        await Assert.ThrowsAsync<RecordRollbackException>(() => other.CommitAsync([new(Missing, null)]).AsTask());
    }

    [TestMethod]
    public async Task BatchChecksEveryPresentAndMissingKeyAgainstLatestCommit()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var anchor = FileRecordRollbackAnchor.Create(Witness);
        var other = FileRecordRollbackAnchor.Open(Witness);
        var second = new RecordFingerprint(new string('C', 64), null);
        await other.CommitAsync([new(Missing, Saved.PayloadDigest)]);
        await anchor.VerifyManyAsync([Saved, second]);
        await Assert.ThrowsAsync<RecordRollbackException>(() => anchor.VerifyManyAsync([second, Missing]).AsTask());
        await other.CommitAsync([new(Saved, null), new(second, Saved.PayloadDigest)]);
        await Assert.ThrowsAsync<RecordRollbackException>(() => anchor.VerifyManyAsync([Missing, second]).AsTask());
        await anchor.VerifyManyAsync([Missing, second with { PayloadDigest = Saved.PayloadDigest }]);
    }

    [TestMethod]
    public void OpeningOnPortableTransfersCannotSilentlySkipHandleChecks()
    {
        using var tree = new TransferTree(new PortableTransferFileSystem(), _root.FullName, null);
        Assert.Throws<PlatformNotSupportedException>(() => tree.TryOpenAnchor("anchor", AnchorAccess.Create, out _));
        Assert.IsFalse(File.Exists(Witness));
        foreach (var architecture in new[] { Architecture.X86, Architecture.X64, Architecture.Arm, Architecture.Arm64 })
            Assert.IsTrue(TransferFileSystem.SupportsLinux(architecture));
        foreach (var architecture in new[] { Architecture.S390x, Architecture.Ppc64le, (Architecture)int.MaxValue })
            Assert.IsFalse(TransferFileSystem.SupportsLinux(architecture));
    }

    [TestMethod]
    public void AReplacedFileIsRejectedEvenWhenTheBytesMatch()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var anchor = FileRecordRollbackAnchor.Create(Witness);
        var original = Witness + ".original";
        File.Move(Witness, original);
        File.Copy(original, Witness);
        Assert.Throws<RecordRollbackException>(() => anchor.Verify(Missing));
        Assert.Throws<RecordRollbackException>(() => anchor.Commit([new(Missing, Saved.PayloadDigest)]));
        CollectionAssert.AreEqual(File.ReadAllBytes(original), File.ReadAllBytes(Witness));
    }

    [TestMethod]
    public void MultipleLinksAreRejectedBeforeOpeningOrUpdatingAWitness()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var owner = FileRecordRollbackAnchor.Create(Witness);
        var original = File.ReadAllBytes(Witness);
        var other = Witness + ".link";
        if (OperatingSystem.IsWindows()) Assert.IsTrue(CreateHardLink(other, Witness, 0));
        else Assert.AreEqual(0, Link(Witness, other));
        Assert.Throws<InvalidDataException>(() => FileRecordRollbackAnchor.Open(other));
        Assert.Throws<InvalidDataException>(() => owner.Verify(Missing));
        Assert.Throws<InvalidDataException>(() => owner.Commit([new(Missing, Saved.PayloadDigest)]));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Witness));
        File.Delete(other);
        owner.Verify(Missing);
    }

    [TestMethod]
    public void LinkToTheOriginalWitnessCannotBeUsedInItsPlace()
    {
        RepositoryTestWitness.RequireNativeFiles();
        var owner = FileRecordRollbackAnchor.Create(Witness);
        var target = Witness + ".original";
        File.Move(Witness, target);
        var original = File.ReadAllBytes(target);
        try { File.CreateSymbolicLink(Witness, target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("Creating a symbolic link requires Windows Developer Mode or an appropriate privilege.");
        }
        try
        {
            Assert.Throws<InvalidDataException>(() => FileRecordRollbackAnchor.Open(Witness));
            Assert.Throws<InvalidDataException>(() => owner.Verify(Missing));
            Assert.Throws<InvalidDataException>(() => owner.Commit([new(Missing, Saved.PayloadDigest)]));
            Assert.Throws<IOException>(() => FileRecordRollbackAnchor.Create(Witness));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(target));
        }
        finally { File.Delete(Witness); }
    }

    [TestMethod]
    public void LinuxWitnessRejectsNonRegularFilesBeforeAnyRead()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux file types only.");
        var owner = FileRecordRollbackAnchor.Create(Witness);
        File.Delete(Witness);
        Assert.AreEqual(0, MakeFifo(Witness, 0x180));
        try
        {
            Assert.Throws<InvalidDataException>(() => FileRecordRollbackAnchor.Open(Witness));
            Assert.Throws<InvalidDataException>(() => owner.Verify(Missing));
            Assert.Throws<InvalidDataException>(() => owner.Commit([new(Missing, Saved.PayloadDigest)]));
        }
        finally { File.Delete(Witness); }
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string name, uint mode);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLink(string name, string existing, nint attributes);

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string existing, string name);
}
