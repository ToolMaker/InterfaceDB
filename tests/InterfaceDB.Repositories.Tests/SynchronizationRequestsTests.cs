// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories.Resilient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Repositories.Resilient;

[TestClass]
public sealed class SynchronizationRequestsTests
{
    [TestMethod]
    public async Task OutageRetainsUnattemptedKeysAndCoalescesAConcurrentEdit()
    {
        var requests = new SynchronizationRequests(2);
        requests.Request("a");
        requests.Request("b");
        requests.Request("b");
        var calls = new List<string?>();
        Assert.IsTrue(await requests.ProcessPassAsync((key, _) =>
        {
            calls.Add(key);
            requests.Request("a");
            return new(new BackgroundRequestOutcome(true, true));
        }, default));
        CollectionAssert.AreEqual(new[] { "a" }, calls);
        Assert.IsFalse(await requests.ProcessPassAsync((key, _) =>
        {
            calls.Add(key);
            if (key == "a") requests.Request("a");
            return new(default(BackgroundRequestOutcome));
        }, default));
        CollectionAssert.AreEqual(new[] { "a", "b", "a" }, calls);
        await requests.ProcessPassAsync((key, _) =>
        {
            calls.Add(key);
            return new(default(BackgroundRequestOutcome));
        }, default);
        CollectionAssert.AreEqual(new[] { "a", "b", "a", "a" }, calls);
    }

    [TestMethod]
    public async Task OverflowRequestsOneFullScanAndPreservesEditsMadeDuringTheScan()
    {
        var requests = new SynchronizationRequests(2);
        Parallel.For(0, 100, i => requests.Request(i.ToString()));
        var calls = new List<string?>();
        await requests.ProcessPassAsync((key, _) =>
        {
            calls.Add(key);
            requests.Request("later");
            return new(default(BackgroundRequestOutcome));
        }, default);
        await requests.ProcessPassAsync((key, _) =>
        {
            calls.Add(key);
            return new(default(BackgroundRequestOutcome));
        }, default);
        CollectionAssert.AreEqual(new string?[] { null, "later" }, calls);
    }

    [TestMethod]
    public void StoppingAfterOneKeyDoesNotAllocateAPendingKeySnapshot()
    {
        static long Run(int count)
        {
            var requests = new SynchronizationRequests(count);
            for (var i = 0; i < count; i++) requests.Request(i.ToString());
            var start = GC.GetAllocatedBytesForCurrentThread();
            var pass = requests.ProcessPassAsync(static (_, _) =>
                new(new BackgroundRequestOutcome(true, true)), default);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.IsTrue(pass.IsCompletedSuccessfully && pass.Result);
            return allocated;
        }
        _ = Run(10);
        var small = Run(100);
        var large = Run(10_000);
        Assert.IsLessThanOrEqualTo(small + 2_048, large);
    }
}
