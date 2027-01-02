// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class SearchIndexWriteBehindTests
{
    [TestMethod]
    public async Task SignalsDuringCheckpoint_AreCoalescedAndRetriedAfterFailure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new AsyncLocal<string?> { Value = "private-request" };
        var observations = new List<string?>();
        var failures = new List<Exception>();
        await using (var worker = new SearchIndexWriteBehind(TimeSpan.FromMilliseconds(5), async () =>
        {
            observations.Add(caller.Value);
            if (observations.Count == 1)
            {
                started.SetResult();
                await release.Task;
                throw new IOException("Simulated failed catalog publication.");
            }
            finished.TrySetResult();
        }, failures.Add))
        {
            worker.Signal();
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                for (var i = 0; i < 1000; i++) worker.Signal();
            }
            finally { release.TrySetResult(); }
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.HasCount(2, observations);
        Assert.IsTrue(observations.All(static item => item is null));
        Assert.IsInstanceOfType<IOException>(failures.Single());
    }

    [TestMethod]
    public async Task Dispose_SkipsLongDelayAndRepeatedShutdownIsSafe()
    {
        var worker = new SearchIndexWriteBehind(TimeSpan.FromDays(1), () => throw new InvalidOperationException(), error => Assert.Fail(error.Message));
        worker.Signal();
        await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await worker.DisposeAsync();
        worker.Signal();
    }

    [TestMethod]
    public void InvalidDelay_DoesNotCreateAnUnboundedOrSpinningWorker()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SearchIndexWriteBehind.Validate(TimeSpan.Zero));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SearchIndexWriteBehind.Validate(TimeSpan.FromDays(2)));
    }
}
