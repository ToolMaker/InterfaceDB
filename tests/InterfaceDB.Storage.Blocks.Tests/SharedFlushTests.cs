// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Engine.Storage.Titan;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Development.Tests.Storage.Blocks;

[TestClass]
public sealed class SharedFlushTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private delegate ValueTask<T> OpenSession<T>(string path, ControlledFlush files, int capacity = 100, int group = 32);
    private static readonly OpenSession<IBlockStore> Blocks = (path, files, capacity, group) =>
        new BlockStoreFactory(files).OpenAsync(path, new() { MaximumRecords = capacity, MaximumPutsPerFlush = group });
    private static readonly OpenSession<IOrderedTreeStore> Tree = (path, files, capacity, group) =>
        new OrderedTreeStoreFactory(files).OpenAsync(path, new() { MaximumRecords = capacity, MaximumPutsPerFlush = group });

    [TestMethod]
    [DataRow(false, 1, 5)]
    [DataRow(false, 2, 3)]
    [DataRow(false, 32, 2)]
    [DataRow(true, 1, 5)]
    [DataRow(true, 2, 3)]
    [DataRow(true, 32, 2)]
    public Task QueuedPutsShareOnlyDurableBarriersAndRespectLimits(bool tree, int group, int flushes)
        => tree ? VerifyCombining(Tree, group, flushes) : VerifyCombining(Blocks, group, flushes);

    private static async Task VerifyCombining<T>(OpenSession<T> open, int group, int flushes)
        where T : IRecordReader, IRecordWriter, IKeyInventory, IAsyncDisposable
    {
        using var root = new ScratchDirectory();
        using var files = new ControlledFlush();
        await using (var store = await open(root.Path, files, group: group))
        {
            await store.SaveOwnedAsync("old", [0]);
            files.Arm();
            using var afterSubmission = new CancellationTokenSource();
            var first = Task.Run(async () => await store.SaveOwnedAsync("old", [9], afterSubmission.Token));
            await files.InFlight.Task.WaitAsync(Timeout);
            try
            {
                // We've submitted bytes, so a late cancellation must not mask the outcome.
                afterSubmission.Cancel();
                Assert.AreEqual((byte)0, (await store.GetAsync("old").AsTask().WaitAsync(Timeout))![0]);
                var others = Enumerable.Range(1, 4)
                    .Select(i => store.SaveOwnedAsync($"k{i}", [(byte)i]).AsTask()).ToArray();
                using var beforeSubmission = new CancellationTokenSource();
                var cancelled = store.SaveOwnedAsync("cancelled", [1], beforeSubmission.Token).AsTask();
                beforeSubmission.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
                Assert.IsFalse(first.IsCompleted);
                Assert.IsTrue(others.All(task => !task.IsCompleted));
                Assert.AreEqual(1, await store.CountAsync());
                files.Release.Set();
                await Task.WhenAll(others.Append(first)).WaitAsync(Timeout);
                Assert.AreEqual(flushes, files.Calls);
            }
            finally { files.Release.Set(); }
        }
        await using var reopened = await open(root.Path, files);
        Assert.AreEqual(5, await reopened.CountAsync());
        Assert.IsNull(await reopened.GetAsync("cancelled"));
        Assert.AreEqual((byte)9, (await reopened.GetAsync("old"))![0]);
        for (var i = 1; i <= 4; i++) Assert.AreEqual((byte)i, (await reopened.GetAsync($"k{i}"))![0]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CapacityRejectionAndRepeatedKeysPreserveIndependentOutcomes(bool tree)
        => tree ? VerifyCapacity(Tree) : VerifyCapacity(Blocks);

    private static async Task VerifyCapacity<T>(OpenSession<T> open)
        where T : IRecordReader, IRecordWriter, IKeyInventory, IAsyncDisposable
    {
        using var root = new ScratchDirectory();
        using var files = new ControlledFlush();
        await using var store = await open(root.Path, files, capacity: 2);
        files.Arm();
        var first = Task.Run(async () => await store.SaveOwnedAsync("base", [1]));
        await files.InFlight.Task.WaitAsync(Timeout);
        var insert = store.SaveOwnedAsync("other", [2]).AsTask();
        var excess = store.SaveOwnedAsync("excess", [3]).AsTask();
        var update = store.SaveOwnedAsync("base", [4]).AsTask();
        var last = store.SaveOwnedAsync("base", [5]).AsTask();
        files.Release.Set();
        await Task.WhenAll(first, insert, update, last).WaitAsync(Timeout);
        await Assert.ThrowsAsync<StorageAdmissionException>(() => excess);
        Assert.AreEqual(4, files.Calls);
        Assert.AreEqual((byte)5, (await store.GetAsync("base"))![0]);
        Assert.AreEqual((byte)2, (await store.GetAsync("other"))![0]);
        Assert.IsNull(await store.GetAsync("excess"));
    }

    [TestMethod]
    [DataRow(false, "io")]
    [DataRow(false, "cancellation")]
    [DataRow(false, "admission")]
    [DataRow(true, "io")]
    [DataRow(true, "cancellation")]
    [DataRow(true, "admission")]
    public Task UncertainSharedFlushStopsEveryMemberAndNeverRetries(bool tree, string error)
        => tree ? VerifyUncertain(Tree, error) : VerifyUncertain(Blocks, error);

    private static async Task VerifyUncertain<T>(OpenSession<T> open, string error)
        where T : IRecordReader, IRecordWriter, IKeyInventory, IAsyncDisposable
    {
        using var root = new ScratchDirectory();
        using var files = new ControlledFlush();
        await using (var store = await open(root.Path, files))
        {
            files.Arm(error);
            var first = Task.Run(async () => await store.SaveOwnedAsync("base", [1]));
            await files.InFlight.Task.WaitAsync(Timeout);
            var a = store.SaveOwnedAsync("a", [2]).AsTask();
            var b = store.SaveOwnedAsync("b", [3]).AsTask();
            files.Release.Set();
            await first.WaitAsync(Timeout);
            await Assert.ThrowsAsync<IOException>(() => a.WaitAsync(Timeout));
            await Assert.ThrowsAsync<IOException>(() => b.WaitAsync(Timeout));
            Assert.AreEqual(2, files.Calls);
            await Assert.ThrowsAsync<IOException>(() => store.GetAsync("base").AsTask());
            await Assert.ThrowsAsync<IOException>(() => store.SaveOwnedAsync("again", [4]).AsTask());
        }
        await using var reopened = await open(root.Path, files);
        Assert.IsTrue(await reopened.ContainsKeyAsync("base"));
        Assert.AreEqual(await reopened.ContainsKeyAsync("a"), await reopened.ContainsKeyAsync("b"));
        Assert.IsFalse(await reopened.ContainsKeyAsync("again"));
    }

    internal sealed class ControlledFlush : IDurableFileSystem, IDisposable
    {
        internal readonly TaskCompletionSource InFlight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new(false);
        internal int Calls;
        private bool _armed;
        private string? _error;
        internal void Arm(string? error = null) { _error = error; _armed = true; }
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle)
        {
            if (_armed)
            {
                var call = Interlocked.Increment(ref Calls);
                if (call == 1)
                {
                    InFlight.SetResult();
                    if (!Release.Wait(Timeout)) throw new TimeoutException("Fixture did not release the first flush.");
                }
                if (call == 2 && _error is not null)
                {
                    throw _error switch
                    {
                        "cancellation" => new OperationCanceledException("Injected after submission."),
                        "admission" => new StorageAdmissionException("Injected after submission."),
                        _ => new IOException("Injected after submission.")
                    };
                }
            }
            DurableFileSystem.Instance.FlushFile(handle);
        }
        public void FlushDirectory(string path) => DurableFileSystem.Instance.FlushDirectory(path);
        public void PublishFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.PublishFile(temporaryPath, finalPath);
        public void ReplaceFile(string temporaryPath, string finalPath) => DurableFileSystem.Instance.ReplaceFile(temporaryPath, finalPath);
        public void Dispose() => Release.Dispose();
    }
}
