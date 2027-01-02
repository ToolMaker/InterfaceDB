// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.DynamicServers;
using InterfaceDB.Networking.Routing.Bandwidth;
using InterfaceDB.Networking.Routing.Groups;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.DynamicServers;

[TestClass]
public sealed class RecoveryTests
{
    [TestMethod]
    public async Task WorkerLossAtTheSameSiteChangesBothLeaseAndSessionButKeepsState()
    {
        await using var lab = new ServerLab();
        await lab.Apply(lab.Frame(1));
        var before = lab.Manager.Current.Sessions.Single();
        var state = lab.Services.GetRequiredService<ILocalGroupState>();
        Assert.IsTrue(state.TryWrite(before.Id, "a", 1, [123]));
        lab.West.Transform = sample => sample with { LostLeaseId = before.ServerLeaseId };
        await lab.Apply(lab.Frame(2));
        var after = lab.Manager.Current.Sessions.Single();
        Assert.AreEqual(before.HostId, after.HostId);
        Assert.AreNotEqual(before.Id, after.Id);
        Assert.AreNotEqual(before.ServerLeaseId, after.ServerLeaseId);
        Assert.IsFalse(state.TryWrite(before.Id, "a", 2, [0]));
        Assert.IsTrue(state.TryRead(after.Id, "a", out var restored));
        Assert.AreEqual((byte)123, restored.Single());
        await lab.Apply(lab.Frame(3)); // Delayed loss report for the retired worker.
        Assert.AreEqual(after.Id, lab.Manager.Current.Sessions.Single().Id);
        Assert.AreEqual(2, lab.West.Starts);
        Assert.AreEqual(1, lab.West.Stops);
    }

    [TestMethod]
    public async Task ReusingATrafficWindowDoesNotExtendEvidenceOrConfirmRecovery()
    {
        await using var lab = new ServerLab(recovery: 3);
        lab.East.Missing = true;
        RelayTrafficWindow? last = null;
        lab.West.Transform = sample => sample with { Traffic = last ??= sample.Traffic };
        for (var i = 1; i <= 4; ++i)
            Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(lab.Frame(i)));
        Assert.AreEqual(1, lab.Status("west").Bandwidth.Upload.RecoveryWindows);
        last = null;
        Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(lab.Frame(5)));
        last = null;
        await lab.Apply(lab.Frame(6));
        for (var i = 7; i <= 12; i++) await lab.Apply(lab.Frame(i));
        Assert.AreEqual(GroupUpdate.Unmeasured, await lab.Step(lab.Frame(13), 500));
        Assert.IsNull(lab.Routes.GetRoute(ServerLab.Flow));
        Assert.AreEqual(ServerPhase.Suspended, lab.Status("west").Phase);
        Assert.AreEqual(0L, lab.Status("west").Bandwidth.ReservedUploadKbps);
    }

    [TestMethod]
    public async Task CancellationDuringMigrationReleasesOnlyTheProposedServer()
    {
        await using var lab = new ServerLab();
        await lab.Apply(lab.Frame(1));
        var incumbent = lab.Routes.GetRoute(ServerLab.Flow)!;
        lab.West.Rtt = 180;
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.OnProbe = async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };
        var change = lab.Step(lab.Frame(3), ct: stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSame(incumbent, lab.Routes.GetRoute(ServerLab.Flow));
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => change);
        Assert.AreSame(incumbent, lab.Routes.GetRoute(ServerLab.Flow));
        Assert.AreEqual(0, lab.West.Stops);
        Assert.AreEqual(1, lab.East.Stops);
        Assert.AreEqual(1L, lab.Manager.Current.Tick);
        lab.OnProbe = null;
        await lab.Apply(lab.Frame(3));
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
    }

    [TestMethod]
    public async Task SlowSiteCannotBlockAHealthyOneAndLateEvidenceCannotChangeOwnership()
    {
        await using var lab = new ServerLab(options: new() { OperationTimeout = TimeSpan.FromMilliseconds(150) });
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.West.OnSample = _ => held.Task;
        try
        {
            await lab.Apply(lab.Frame(1)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
            Assert.AreEqual(0, lab.West.Starts);
        }
        finally { held.TrySetResult(); }
        Assert.AreEqual(GroupUpdate.Superseded, await lab.Step(lab.Frame(1)));
        Assert.AreEqual(1, lab.West.Samples);
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
    }

    [TestMethod]
    public async Task RejectingAStateTransferLeavesTheOldHostServingAndAllowsRetry()
    {
        var owner = new Owner();
        await using var lab = new ServerLab(configure: s => s.AddScoped<IGroupHandover>(_ => owner));
        await lab.Apply(lab.Frame(1));
        var before = lab.Manager.Current;
        var active = lab.Routes.GetRoute(ServerLab.Flow);
        lab.West.Rtt = 180;
        owner.Reject = true;
        Assert.AreEqual(GroupUpdate.Rejected, await lab.Step(lab.Frame(3)));
        Assert.AreSame(before, lab.Manager.Current);
        Assert.AreSame(active, lab.Routes.GetRoute(ServerLab.Flow));
        Assert.AreEqual(1, lab.East.Stops);
        Assert.AreEqual(0, lab.West.Stops);
        Assert.AreEqual(GroupUpdate.Superseded, await lab.Step(lab.Frame(2)));
        owner.Reject = false;
        await lab.Apply(lab.Frame(3));
        Assert.AreEqual("east", lab.Routes.GetRoute(ServerLab.Flow)!.NextHop);
    }

    private sealed class Owner : IGroupHandover
    {
        public GroupPlan Current { get; private set; } = GroupPlan.Empty;
        public bool Reject;
        public ValueTask<bool> TryCommitAsync(GroupPlan expected, GroupPlan proposed, CancellationToken ct)
        {
            Assert.AreSame(expected, Current);
            Assert.IsTrue(proposed.Sessions.All(g => g.ServerLeaseId.HasValue));
            if (Reject) return ValueTask.FromResult(false);
            Current = proposed;
            return ValueTask.FromResult(true);
        }
    }
}
