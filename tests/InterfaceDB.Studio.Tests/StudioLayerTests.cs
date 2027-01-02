// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

global using InterfaceDB.Engine.Caching;
global using InterfaceDB.Repositories.Reporting;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using InterfaceDB.Development.Samples.Designer;
using InterfaceDB.Repositories;
using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class StudioLayerTests
{
    private static readonly GroupQuery ByName = new("Name", GroupOperation.Count);
    private static readonly GroupQuery Orders = new("Status", GroupOperation.Sum, "Total");

    private sealed class Clock : TimeProvider
    {
        public long ElapsedSeconds { get; set; }
        public override long GetTimestamp() => ElapsedSeconds * TimestampFrequency;
    }

    private sealed class Workspace
    {
        public Clock Clock { get; } = new();
        public Guid? Snapshot { get; set; } = Guid.NewGuid();
        public bool Active { get; set; } = true;
        public ReadProbe<IExample> Probe { get; set; } =
            (ReadProbe<IExample>)ReadProbe<IExample>.From(new Example("A"), new Example("B"), new Example("A"));
        public StudioLayerOptions Options => new()
        {
            Dimensions = ["Name"], AllowRecordCache = true, AllowReportCache = true, LifetimeSeconds = 10,
            SnapshotId = _ => Snapshot
        };

        public ServiceProvider Open(StudioLayerOptions? options = null) => new ServiceCollection()
            .AddSingleton<TimeProvider>(Clock)
            .AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddStudioRepository<IExample>(new("example") { Fields = ["Name", "Secret"], Layers = options ?? Options },
                (_, _) => Active ? StudioRepository<IExample>.ForUser((IRepository<IExample>)Probe,
                    new(Fixture.Issuer, "alice")) : null)
            .BuildServiceProvider(validateScopes: true);
    }

    [TestMethod]
    public async Task PageAndReport_UseIndependentKeys_AdmissionAndExpiry()
    {
        var w = new Workspace();
        await using var provider = w.Open();
        await using var scope = provider.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var user = Fixture.Identity("alice");
        ValueTask<StudioPageRead> Page(CacheRead mode, int offset = 0) => host.ReadRecordsAsync(user, "example", offset, mode);
        ValueTask<StudioReportRead> Report(CacheRead mode) => host.ReadReportAsync(user, "example", ByName, mode);
        var settings = host.DescribeLayers(user).Single();
        settings.Dimensions[0] = "Secret";
        Assert.AreEqual("Name", host.DescribeLayers(user).Single().Dimensions.Single());
        Assert.AreEqual(StudioReadSource.Miss, (await Page(CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Miss, (await Report(CacheRead.CacheOnly)).Source);
        Assert.AreEqual(0, w.Probe.Enumerated);
        var bypass = await Report(CacheRead.Bypass);
        Assert.AreEqual(3m, bypass.Result!.Total);
        Assert.AreEqual(StudioReadSource.Miss, (await Report(CacheRead.CacheOnly)).Source);
        var first = await Report(CacheRead.ReadThrough);
        Assert.AreEqual(StudioReadSource.Repository, first.Source);
        first.Result!.Rows[0] = new("tampered", 1, 1);
        var hit = await Report(CacheRead.CacheOnly);
        Assert.AreEqual(StudioReadSource.Cache, hit.Source);
        Assert.AreEqual(first.CapturedAt, hit.CapturedAt);
        Assert.AreEqual(new GroupRow("A", 2, 2), hit.Result!.Rows[0]);
        Assert.AreEqual(2, w.Probe.Scans);
        Assert.AreEqual(StudioReadSource.Miss, (await Page(CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Repository, (await Page(CacheRead.Bypass)).Source);
        Assert.AreEqual(StudioReadSource.Miss, (await Page(CacheRead.CacheOnly)).Source);
        w.Clock.ElapsedSeconds = 5;
        var page = await Page(CacheRead.ReadThrough);
        page.Page!.Rows[0].Cells[0] = new("Name", "tampered");
        Assert.AreEqual(StudioReadSource.Miss, (await Page(CacheRead.CacheOnly, 20)).Source);
        Assert.AreEqual("A", (await Page(CacheRead.CacheOnly)).Page!.Rows[0].Cells[0].Value);
        Assert.AreEqual(12, w.Probe.Enumerated);
        w.Clock.ElapsedSeconds = 10;
        Assert.AreEqual(StudioReadSource.Miss, (await Report(CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Cache, (await Page(CacheRead.ReadThrough)).Source);
        Assert.AreEqual(StudioReadSource.Repository, (await Report(CacheRead.Refresh)).Source);
        w.Clock.ElapsedSeconds = 15;
        Assert.AreEqual(StudioReadSource.Miss, (await Page(CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Cache, (await Report(CacheRead.ReadThrough)).Source);
        Assert.AreEqual(3, w.Probe.Scans);
    }

    [TestMethod]
    public async Task HitsStillRequireAuthorization_ScopeGenerationAndRepositoryInstance()
    {
        var w = new Workspace();
        await using var services = w.Open();
        await using var scope = services.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var alice = Fixture.Identity("alice");
        await host.ReadReportAsync(alice, "example", ByName, CacheRead.Refresh);
        await host.ReadRecordsAsync(alice, "example", 0, CacheRead.Refresh);
        foreach (var id in new[] { Fixture.Identity("bob"), Fixture.Identity("alice", "member"),
            Fixture.Identity("alice", issuer: "another"), Fixture.Identity("alice", seconds: -1), alice })
        {
            w.Active = id != alice;
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                host.ReadReportAsync(id, "example", ByName, CacheRead.CacheOnly).AsTask());
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                host.ReadRecordsAsync(id, "example", 0, CacheRead.ReadThrough).AsTask());
        }
        Assert.AreEqual(6, w.Probe.Enumerated);
        w.Active = true;
        var original = w.Probe;
        w.Probe = (ReadProbe<IExample>)ReadProbe<IExample>.From(new Example("replacement"));
        Assert.AreEqual(StudioReadSource.Miss, (await host.ReadRecordsAsync(alice, "example", 0, CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Miss, (await host.ReadReportAsync(alice, "example", ByName, CacheRead.CacheOnly)).Source);
        w.Probe = original;
        w.Snapshot = Guid.NewGuid();
        Assert.AreEqual(StudioReadSource.Miss, (await host.ReadReportAsync(alice, "example", ByName, CacheRead.CacheOnly)).Source);
        w.Snapshot = null;
        Assert.AreEqual(StudioReadSource.Changed, (await host.ReadRecordsAsync(alice, "example", 0, CacheRead.ReadThrough)).Source);
        Assert.AreEqual(6, w.Probe.Enumerated);
    }

    [TestMethod]
    public async Task ConcurrentReadThrough_ReusesOneScanAcrossViewers_AndDoesNotHoldUpCacheOnly()
    {
        var w = new Workspace();
        await using var provider = w.Open();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        w.Probe.BeforeReadAsync = () => release.Task.WaitAsync(deadline.Token);
        async Task<StudioReportRead> Request(CacheRead mode, CancellationToken token)
        {
            await using var scope = provider.CreateAsyncScope();
            var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
            return await host.ReadReportAsync(Fixture.Identity("alice"), "example", ByName, mode, token);
        }
        var viewers = Enumerable.Range(0, 16).Select(_ => Request(CacheRead.ReadThrough, deadline.Token)).ToArray();
        try
        {
            var miss = await Request(CacheRead.CacheOnly, deadline.Token);
            Assert.AreEqual(StudioReadSource.Miss, miss.Source);
            Assert.AreEqual(1, w.Probe.Scans, "One active scan should serve the same authorized report.");
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var waiter = Request(CacheRead.ReadThrough, cancelled.Token);
            await cancelled.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => waiter);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(viewers);
        }
        var reads = await Task.WhenAll(viewers);
        Assert.AreEqual(1, w.Probe.Scans);
        Assert.AreEqual(1, reads.Count(r => r.Source == StudioReadSource.Repository));
        Assert.AreEqual(15, reads.Count(r => r.Source == StudioReadSource.Cache));
        Assert.IsTrue(reads.All(r => r.Result!.Total == 3m));
        reads[0].Result!.Rows[0] = new("changed", 0, null);
        Assert.IsTrue(reads.Skip(1).All(r => r.Result!.Rows[0].Label == "A"));
    }

    [TestMethod]
    public async Task MissingTotalsForDifferentCallers_DoNotJoinOrReuseEachOthersFills()
    {
        // Even when an explicitly shared store has the very same object and generation, a hit
        // and a pending fill must remain inside the requesting account.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var repo = ReadProbe<IProduct>.From(new Product { Category = "Books", UnitPrice = 7m });
        var probe = (ReadProbe<IProduct>)repo;
        var snapshot = Guid.NewGuid();
        probe.BeforeReadAsync = () => release.Task.WaitAsync(deadline.Token);
        await using var services = new ServiceCollection()
            .AddKeyedSingleton("products", repo)
            .AddInterfaceDbStudio(new() { RequiredRole = "designer" })
            .AddSharedStudioRepository<IProduct>(new("products")
            {
                Fields = ["Category", "UnitPrice"],
                Layers = new()
                {
                    AllowRecordCache = true, AllowReportCache = true,
                    Dimensions = ["Category"], Measures = ["UnitPrice"], SnapshotId = _ => snapshot
                }
            }, Fixture.Issuer, _ => true).BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var query = new GroupQuery("Category", GroupOperation.Sum, "UnitPrice");
        var alice = Fixture.Identity("alice");
        var bob = Fixture.Identity("bob");
        var first = host.ReadReportAsync(alice, "products", query, CacheRead.ReadThrough, deadline.Token).AsTask();
        try
        {
            probe.BeforeReadAsync = null;
            var second = await host.ReadReportAsync(bob, "products", query, CacheRead.ReadThrough, deadline.Token);
            Assert.AreEqual(StudioReadSource.Repository, second.Source);
            Assert.AreEqual(2, probe.Scans);
            Assert.AreEqual(StudioReadSource.Miss,
                (await host.ReadReportAsync(alice, "products", query, CacheRead.CacheOnly)).Source);
            Assert.AreEqual(StudioReadSource.Cache,
                (await host.ReadReportAsync(bob, "products", query, CacheRead.CacheOnly)).Source);
            await host.ReadRecordsAsync(bob, "products", 0, CacheRead.ReadThrough);
            Assert.AreEqual(StudioReadSource.Miss,
                (await host.ReadRecordsAsync(alice, "products", 0, CacheRead.CacheOnly)).Source);
        }
        finally
        {
            release.TrySetResult();
            await first;
        }
        Assert.AreEqual(StudioReadSource.Repository, (await first).Source);
    }

    [TestMethod]
    public async Task FailedFill_DoesNotPoisonAWaitingReader_OrOverrideARevocation()
    {
        foreach (var revoke in new[] { false, true })
        {
            var w = new Workspace();
            await using var provider = w.Open();
            await using var scope = provider.CreateAsyncScope();
            var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
            var user = Fixture.Identity("alice");
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            w.Probe.BeforeReadAsync = () => release.Task.WaitAsync(deadline.Token);
            var first = host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough, deadline.Token).AsTask();
            var second = host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough, deadline.Token).AsTask();
            w.Probe.BeforeReadAsync = null;
            w.Active = !revoke;
            release.SetException(new IOException("Read interrupted."));
            await Assert.ThrowsExactlyAsync<IOException>(() => first);
            if (revoke)
            {
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => second);
                Assert.AreEqual(1, w.Probe.Scans);
            }
            else
            {
                Assert.AreEqual(3m, (await second).Result!.Total);
                Assert.AreEqual(2, w.Probe.Scans);
            }
        }
    }

    [TestMethod]
    public async Task OverlappingChangesInvalidateBothLayers_UntilAllOutcomesAreKnown()
    {
        ICacheGeneration generation = new CacheGeneration();
        var w = new Workspace();
        var initial = generation.Current;
        Assert.IsNotNull(initial);
        await using var provider = w.Open(w.Options with { SnapshotId = _ => generation.Current });
        await using var scope = provider.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var user = Fixture.Identity("alice");
        async Task Check(CacheRead mode, StudioReadSource source)
        {
            Assert.AreEqual(source, (await host.ReadRecordsAsync(user, "example", 0, mode)).Source);
            Assert.AreEqual(source, (await host.ReadReportAsync(user, "example", ByName, mode)).Source);
        }
        await Check(CacheRead.ReadThrough, StudioReadSource.Repository);
        await Check(CacheRead.CacheOnly, StudioReadSource.Cache);
        using (var first = generation.BeginChange())
        using (var second = generation.BeginChange())
        {
            await Check(CacheRead.ReadThrough, StudioReadSource.Changed);
            second.Complete();
            second.Complete();
            await Check(CacheRead.CacheOnly, StudioReadSource.Changed);
            w.Probe.Items = [new Example("C")];
            first.Complete();
        }
        Assert.AreNotEqual(initial, generation.Current);
        await Check(CacheRead.CacheOnly, StudioReadSource.Miss);
        var updated = await host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough);
        Assert.AreEqual(new GroupRow("C", 1, 1), updated.Result!.Rows.Single());
        using (var known = generation.BeginChange())
        {
            using (generation.BeginChange()) { } // Simulate an exception, no confirmation.
            known.Complete();
        }
        using (var later = generation.BeginChange()) later.Complete();
        Assert.IsNull(generation.Current);
        await Check(CacheRead.Refresh, StudioReadSource.Changed);
        Assert.AreEqual(7, w.Probe.Enumerated);
    }

    [TestMethod]
    public async Task CacheRequiresAnIndependentLocalRead_EvenWhenSettingsPermitBothCaches()
    {
        var w = new Workspace();
        await using var provider = w.Open(w.Options with
        {
            DefaultRecordRead = CacheRead.CacheOnly, DefaultReportRead = CacheRead.ReadThrough
        });
        await using var scope = provider.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var user = Fixture.Identity("alice");
        var local = host.DescribeLayers(user).Single();
        Assert.AreEqual(CacheRead.CacheOnly, local.DefaultRecordRead);
        Assert.AreEqual(CacheRead.ReadThrough, local.DefaultReportRead);
        await host.ReadRecordsAsync(user, "example", 0, CacheRead.Refresh);
        await host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough);
        foreach (var mode in Enum.GetValues<RepositoryPlacement>())
        {
            w.Probe.Placement = mode;
            w.Probe.SupportsDetachedReads = mode != RepositoryPlacement.Local;
            var policy = host.DescribeLayers(user).Single();
            Assert.AreEqual(mode, policy.Mode);
            Assert.IsFalse(policy.RecordCache || policy.ReportCache);
            Assert.AreEqual(CacheRead.Bypass, policy.DefaultRecordRead);
            Assert.AreEqual(CacheRead.Bypass, policy.DefaultReportRead);
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                host.ReadRecordsAsync(user, "example", 0, CacheRead.CacheOnly).AsTask());
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough).AsTask());
        }
        Assert.AreEqual(6, w.Probe.Enumerated);
    }

    [TestMethod]
    public async Task UnstableScan_DoesNotCacheOrReturnPartialData()
    {
        var w = new Workspace();
        await using var services = w.Open();
        await using var scope = services.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var user = Fixture.Identity("alice");
        var initial = w.Snapshot;
        w.Probe.OnRead = () => w.Snapshot = Guid.NewGuid();
        var report = await host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough);
        Assert.AreEqual(StudioReadSource.Changed, report.Source);
        Assert.IsNull(report.Result);
        var page = await host.ReadRecordsAsync(user, "example", 0, CacheRead.ReadThrough);
        Assert.AreEqual(StudioReadSource.Changed, page.Source);
        Assert.IsNull(page.Page);
        w.Snapshot = initial;
        Assert.AreEqual(StudioReadSource.Miss, (await host.ReadReportAsync(user, "example", ByName, CacheRead.CacheOnly)).Source);
        w.Probe.OnRead = () => w.Active = false;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough).AsTask());
        w.Active = true;
        using var cancel = new CancellationTokenSource();
        w.Probe.OnRead = cancel.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough, cancel.Token).AsTask());
        Assert.AreEqual(StudioReadSource.Miss, (await host.ReadReportAsync(user, "example", ByName, CacheRead.CacheOnly)).Source);
    }

    [TestMethod]
    public async Task GroupFieldsAndCapabilities_AreExplicitAllowLists()
    {
        var w = new Workspace();
        var valid = w.Options;
        foreach (var bad in new[]
        {
            valid with { SnapshotId = null }, valid with { MaximumRows = 0 }, valid with { MaximumGroups = 1_001 },
            valid with { LifetimeSeconds = 0 }, valid with { Dimensions = ["Name", "Name"] },
            valid with { Dimensions = ["Hidden"] }, valid with { Dimensions = ["Secret"] },
            valid with { Measures = ["Name"] }, valid with { Dimensions = [] },
            valid with { DefaultRecordRead = CacheRead.Refresh }, valid with { DefaultReportRead = (CacheRead)65 },
            valid with { DefaultRecordRead = CacheRead.CacheOnly, AllowRecordCache = false },
            valid with { DefaultReportRead = CacheRead.ReadThrough, AllowReportCache = false }
        })
        {
            await using var invalid = w.Open(bad);
            await using var inner = invalid.CreateAsyncScope();
            Assert.ThrowsExactly<ArgumentException>(() => inner.ServiceProvider.GetRequiredService<IStudioLayerHost>());
        }
        await using var services = w.Open(valid with { AllowReportCache = false, AllowRecordCache = false });
        await using var scope = services.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
        var user = Fixture.Identity("alice");
        foreach (var bad in new GroupQuery[] { new("Secret", GroupOperation.Count), new("Hidden", GroupOperation.Count),
            new("Name", GroupOperation.Count, "Name"), new("Name", GroupOperation.Sum, "Name"), new("Name", (GroupOperation)99) })
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                host.ReadReportAsync(user, "example", bad, CacheRead.Bypass).AsTask());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough).AsTask());
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            host.ReadRecordsAsync(user, "example", 0, CacheRead.Refresh).AsTask());
        Assert.AreEqual(3m, (await host.ReadReportAsync(user, "example", ByName, CacheRead.Bypass)).Result!.Total);
        w.Probe.SupportsReportScan = false;
        Assert.IsEmpty(host.DescribeLayers(user).Single().Dimensions);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            host.ReadReportAsync(user, "example", ByName, CacheRead.Bypass).AsTask());
        Assert.AreEqual(3, w.Probe.Enumerated);
    }

    [TestMethod]
    public async Task BoundedCache_EvictsLeastRecentlyUsed_AndSkipsOversizedValues()
    {
        var w = new Workspace();
        await using var provider = w.Open();
        var pages = provider.GetRequiredService<ICache<StudioPage>>();
        var reports = provider.GetRequiredService<ICache<GroupResult>>();
        var scope = new StudioCacheKey("example", Fixture.Issuer, "alice", null, null, Guid.NewGuid(), Guid.NewGuid(), 0, null);
        StudioCacheKey Key(int i) => scope with { Offset = i * StudioLimits.PageSize };
        var resultKey = scope with { Offset = null, Query = ByName };
        reports.Store(resultKey, new([], 0, 0), DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10));
        void Store(int i, string text = "A") => pages.Store(Key(i), new("example", i * 20, null, [new([new("Name", text)])]),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10));
        for (var i = 0; i < 64; i++) Store(i);
        Assert.IsTrue(pages.TryRead(Key(0), out _, out _));
        Store(64);
        Assert.IsFalse(pages.TryRead(Key(1), out _, out _));
        Assert.IsTrue(pages.TryRead(Key(0), out _, out _));
        Store(0, new string('x', 1_000_000));
        Assert.IsFalse(pages.TryRead(Key(0), out _, out _));
        Assert.IsTrue(reports.TryRead(resultKey, out _, out _));
        reports.Invalidate(resultKey);
        Assert.IsFalse(reports.TryRead(resultKey, out _, out _));
        Assert.DoesNotContain("alice", resultKey.ToString());
    }

    [TestMethod]
    public async Task NoPartialTotals_WhenRowsOrGroupsExceedTheLimit()
    {
        var w = new Workspace();
        foreach (var options in new[] { w.Options with { MaximumRows = 2 }, w.Options with { MaximumGroups = 1 } })
        {
            await using var provider = w.Open(options);
            await using var scope = provider.CreateAsyncScope();
            var host = scope.ServiceProvider.GetRequiredService<IStudioLayerHost>();
            var user = Fixture.Identity("alice");
            var read = await host.ReadReportAsync(user, "example", ByName, CacheRead.ReadThrough);
            Assert.IsNull(read.Result);
            Assert.AreEqual(StudioReadSource.Limit, read.Source);
            Assert.AreEqual(StudioReadSource.Miss, (await host.ReadReportAsync(user, "example", ByName, CacheRead.CacheOnly)).Source);
        }
    }

    [TestMethod]
    public async Task Group_AveragesOnlyActualValues_DistinguishesNullAndEmptyAndSortsOrdinally()
    {
        IGroup group = new StreamingGroup();
        static async IAsyncEnumerable<GroupInput> Values()
        {
            await Task.Yield();
            yield return new("x", 9);
            yield return new(null, null);
            yield return new("", -3);
            yield return new("x", 6);
            yield return new("x", null);
        }
        var avg = await group.CalculateAsync(GroupOperation.Average, Values(), 5, 3);
        Assert.AreEqual(4m, avg.Total);
        CollectionAssert.AreEqual(new GroupRow[] { new(null, 1, null), new("", 1, -3), new("x", 3, 7.5m) }, avg.Rows);
        Assert.AreEqual(5m, (await group.CalculateAsync(GroupOperation.Count, Values(), 5, 3)).Total);
        Assert.AreEqual(-3m, (await group.CalculateAsync(GroupOperation.Minimum, Values(), 5, 3)).Total);
        Assert.AreEqual(9m, (await group.CalculateAsync(GroupOperation.Maximum, Values(), 5, 3)).Total);
        Assert.AreEqual(12m, (await group.CalculateAsync(GroupOperation.Sum, Values(), 5, 3)).Total);
    }

    [TestMethod]
    public async Task Sample_ReportUsesEveryPage_ExcludesEncryptedProperties_AndSeparatesLayerResults()
    {
        await using var sample = await SampleWorkspace.OpenAsync(SampleWorkspaceTests.Scratch);
        var layers = (IStudioLayerClient)sample.Client;
        var settings = await layers.DescribeLayersAsync();
        Assert.AreEqual(4, settings.Length);
        Assert.AreEqual(InterfaceDB.Repositories.Adapters.Memory.MemoryWriteMode.MemoryOnly,
            settings.Single(l => l.Alias == "shopping-cart").MemoryWrites);
        Assert.IsTrue(settings.Where(l => l.Alias != "shopping-cart").All(l => l.MemoryWrites is null));
        Assert.AreEqual(6m, (await layers.ReadReportAsync("shopping-cart",
            new("Name", GroupOperation.Sum, "Quantity"), CacheRead.Bypass)).Result!.Total);
        Assert.IsTrue(settings.All(l => l.RecordCache && l.ReportCache && l.Mode == RepositoryPlacement.Local));
        var summary = (await layers.ReadReportAsync("orders", Orders, CacheRead.ReadThrough)).Result!;
        Assert.AreEqual(45, summary.Records);
        Assert.AreEqual(10807.20m, summary.Total);
        Assert.AreEqual(new GroupRow("Delivered", 11, 2775.90m), summary.Rows.Single(r => r.Label == "Delivered"));
        Assert.AreEqual(StudioReadSource.Miss, (await layers.ReadRecordsAsync("orders", 0, CacheRead.CacheOnly)).Source);
        var page = (await layers.ReadRecordsAsync("orders", 0, CacheRead.ReadThrough)).Page!;
        page.Rows[0].Cells.Single(c => c.Name == "Items").Members![0].Members![0] = new("fake", "edited");
        var again = (await layers.ReadRecordsAsync("orders", 0, CacheRead.CacheOnly)).Page!;
        Assert.DoesNotContain("edited", JsonSerializer.Serialize(again));
        Assert.DoesNotContain("Sample confidential note", JsonSerializer.Serialize(again));
        Assert.AreEqual(StudioReadSource.Miss, (await layers.ReadRecordsAsync("orders", 20, CacheRead.CacheOnly)).Source);
        Assert.AreEqual(StudioReadSource.Miss, (await layers.ReadReportAsync("orders",
            new("Currency", GroupOperation.Sum, "Total"), CacheRead.CacheOnly)).Source);
        Assert.AreEqual(600.40m, (await layers.ReadReportAsync("products",
            new("Category", GroupOperation.Sum, "UnitPrice"), CacheRead.Bypass)).Result!.Total);
        Assert.AreEqual(11m, (await layers.ReadReportAsync("deliveries",
            new("Method", GroupOperation.Count), CacheRead.Bypass)).Result!.Total);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            layers.ReadReportAsync("orders", new("Notes", GroupOperation.Count), CacheRead.Bypass).AsTask());
        if (Environment.GetEnvironmentVariable("IDB_CACHE_TIMINGS") == "1")
            await TimeReads(layers, again, summary);
    }

    private static async Task TimeReads(IStudioLayerClient layers, StudioPage expected, GroupResult summary)
    {
        var expectedPage = JsonSerializer.Serialize(expected);
        var expectedReport = JsonSerializer.Serialize(summary);
        Console.WriteLine("sample,page_bypass_ms,page_hit_ms,report_bypass_ms,report_hit_ms");
        for (var i = -24; i <= 100; i++)
        {
            var times = new double[4];
            for (int j = 0; j < 4; j++)
            {
                // Rotate which path runs first. Compare the entire payload outside the measured interval.
                int slot = (j + i + 24) % 4;
                var mode = slot % 2 == 0 ? CacheRead.Bypass : CacheRead.ReadThrough;
                var source = mode == CacheRead.Bypass ? StudioReadSource.Repository : StudioReadSource.Cache;
                long start = Stopwatch.GetTimestamp();
                if (slot < 2)
                {
                    var read = await layers.ReadRecordsAsync("orders", 0, mode);
                    times[slot] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Assert.AreEqual(source, read.Source);
                    Assert.AreEqual(expectedPage, JsonSerializer.Serialize(read.Page));
                }
                else
                {
                    var read = await layers.ReadReportAsync("orders", Orders, mode);
                    times[slot] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Assert.AreEqual(source, read.Source);
                    Assert.AreEqual(expectedReport, JsonSerializer.Serialize(read.Result));
                }
            }
            if (i > 0) Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{i},{times[0]:F6},{times[1]:F6},{times[2]:F6},{times[3]:F6}"));
        }
    }
}
