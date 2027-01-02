// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class StudioViewTests
{
    private sealed class DesignClient(DateTimeOffset expiry, Exception? failure = null) : IStudioClient
    {
        public int Reads { get; private set; }
        public int Catalogues { get; private set; }

        public ValueTask<StudioCatalogue> GetCatalogueAsync(CancellationToken cancellationToken = default)
        {
            Catalogues++;
            if (failure is not null) throw failure;
            return ValueTask.FromResult(new StudioCatalogue(expiry,
                [new("orders", "IOrder", "1.0", "SegmentCore", "User", false,
                    ["Order"], ["IReference"], ["StorageAccess(User)"],
                    [new("Note", "string", "IOrder", ["EncryptedStorageField"], true, false)])], []));
        }

        public ValueTask<StudioPage> ReadPageAsync(string alias, int offset, CancellationToken cancellationToken = default)
        {
            Reads++;
            throw new AssertFailedException("Design must not fetch records.");
        }
    }

    private static ParameterView Parameters(IStudioClient client) => ParameterView.FromDictionary(
        new Dictionary<string, object?> { ["Client"] = client, ["WorkspaceName"] = "<private>" });

    private sealed class LayerClient(CacheRead initial, MemoryWriteMode? writes = null) : IStudioClient, IStudioLayerClient
    {
        public ValueTask<StudioCatalogue> GetCatalogueAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new StudioCatalogue(DateTimeOffset.MaxValue,
                [new("orders", "IOrder", "1", writes.HasValue ? "Memory" : "SegmentCore", "User", true, ["Order"], [], [],
                    [new("Status", "string", "IOrder", [], false, true)])], []));

        public ValueTask<StudioLayerInfo[]> DescribeLayersAsync(CancellationToken token = default) =>
            ValueTask.FromResult<StudioLayerInfo[]>([new("orders", RepositoryPlacement.Local,
                StorageObjectCacheMode.WeakObject, true, true, ["Status"], [], 60, initial) { MemoryWrites = writes }]);

        public ValueTask<StudioPage> ReadPageAsync(string alias, int offset, CancellationToken cancellationToken = default)
            => throw new AssertFailedException("Design must not read a page.");
        public ValueTask<StudioPageRead> ReadRecordsAsync(string alias, int offset, CacheRead mode, CancellationToken token = default)
            => throw new AssertFailedException("Design must not prime the page cache.");
        public ValueTask<StudioReportRead> ReadReportAsync(string alias, GroupQuery group, CacheRead mode, CancellationToken token = default)
            => throw new AssertFailedException("Design must not run a scan.");
    }

    [TestMethod]
    [DataRow(MemoryWriteMode.MemoryOnly, "Memory only", "Cleared when the repository closes.")]
    [DataRow(MemoryWriteMode.WriteThrough, "Write through", "Waits for every backing store.")]
    [DataRow(MemoryWriteMode.WriteBehind, "Write behind", "Saves in the background.")]
    public async Task Diagram_ShowsMemoryAcknowledgementSeparatelyFromPageCaching(MemoryWriteMode writes, string label, string hint)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<StudioExplorer>(Parameters(new LayerClient(CacheRead.Bypass, writes)))).ToHtmlString());
        foreach (var text in new[] { label, hint, "Memory", "Add cache", "Add group", "Weak", "Writes" }) Assert.Contains(text, html);
        Assert.Contains("Powered by ", html);
        Assert.Contains("href=\"https://github.com/ToolMaker/InterfaceDB\"", html);
        Assert.AreEqual(2, html.Split("Powered by ").Length);
    }

    [TestMethod]
    public async Task Diagram_OffersHostApprovedLayersAndReflectsTheDefaultWithoutPreloading()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        foreach (var initial in new[] { CacheRead.Bypass, CacheRead.ReadThrough, CacheRead.CacheOnly })
        {
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<StudioExplorer>(Parameters(new LayerClient(initial)))).ToHtmlString());
            foreach (var label in new[] { "IOrder", "SegmentCore", "Weak", "Add group" }) Assert.Contains(label, html);
            if (initial == CacheRead.Bypass) Assert.Contains("Add cache", html);
            else
            {
                Assert.DoesNotContain("Add cache", html);
                Assert.Contains("Record cache", html);
                Assert.Contains(StudioLayerState.ModeLabel(initial), html);
            }
        }
    }

    [TestMethod]
    public async Task RazorDesign_RendersPropertiesAndScope_EncodesHostText_AndNeverReadsData()
    {
        var client = new DesignClient(DateTimeOffset.UtcNow.AddMinutes(1));
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<StudioExplorer>(Parameters(client))).ToHtmlString());
        foreach (var text in new[] { "&lt;private&gt;", "IOrder", "[EncryptedStorageField]", "[StorageAccess(User)]",
            "IReference", "SegmentCore", "Value masked", "Design only", "Implementations" })
            Assert.Contains(text, html);
        Assert.DoesNotContain("View data", html);
        Assert.DoesNotContain("Add cache", html);
        Assert.DoesNotContain("Add group", html);
        Assert.DoesNotContain("<private>", html);
        Assert.AreEqual(0, client.Reads);
        Assert.Contains("data-mode=\"Light\"", html);
        Assert.Contains("data-accent=\"Teal\"", html);
        Assert.Contains("aria-label=\"Color scheme\"", html);
        Assert.Contains("_content/InterfaceDB.Studio/idb.svg", html);
    }

    private sealed class EmbeddedHost : ComponentBase
    {
        [Parameter] public IStudioClient Client { get; set; } = default!;
        [Parameter] public Action<Action<StudioAppearance>> Attach { get; set; } = default!;
        private StudioAppearance _appearance;

        protected override void OnInitialized() => Attach(value =>
        {
            _appearance = value;
            StateHasChanged();
        });

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenComponent<StudioExplorer>(0);
            builder.AddAttribute(1, nameof(StudioExplorer.Client), Client);
            builder.AddAttribute(2, nameof(StudioExplorer.Appearance), _appearance);
            builder.CloseComponent();
        }
    }

    [TestMethod]
    public async Task EmbeddedAppearance_UpdatesInPlace_WithoutReadingOrReconnecting()
    {
        var client = new DesignClient(DateTimeOffset.MaxValue);
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Action<StudioAppearance>? apply = null;
            var root = await renderer.RenderComponentAsync<EmbeddedHost>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(EmbeddedHost.Client)] = client,
                    [nameof(EmbeddedHost.Attach)] = (Action<Action<StudioAppearance>>)(callback => apply = callback)
                }));
            Assert.IsNotNull(apply);
            foreach (var mode in Enum.GetValues<StudioColorMode>())
            foreach (var accent in Enum.GetValues<StudioAccent>())
            {
                apply(new(mode, accent));
                var html = root.ToHtmlString();
                Assert.Contains($"data-mode=\"{mode}\"", html);
                Assert.Contains($"data-accent=\"{accent}\"", html);
                Assert.Contains("Design only", html);
                Assert.Contains("Value masked", html);
            }
            apply(StudioAppearance.Default);
            Assert.Contains("data-mode=\"Light\"", root.ToHtmlString());
            Assert.Contains("data-accent=\"Teal\"", root.ToHtmlString());
            Assert.AreEqual(1, client.Catalogues);
            Assert.AreEqual(0, client.Reads);
        });
    }

    [TestMethod]
    public async Task RazorView_DropsTheDiagramAfterSessionExpiry()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var client = new DesignClient(DateTimeOffset.UtcNow.AddSeconds(2));
        var view = await renderer.Dispatcher.InvokeAsync(async () =>
            await renderer.RenderComponentAsync<StudioExplorer>(Parameters(client)));
        Assert.Contains("IOrder", await renderer.Dispatcher.InvokeAsync(view.ToHtmlString));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var text = await renderer.Dispatcher.InvokeAsync(view.ToHtmlString);
            if (text.Contains("Access unavailable", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("IOrder", text);
                break;
            }
            await Task.Delay(40, deadline.Token);
        }
    }

    [TestMethod]
    public async Task FailureTextNeverIncludesProviderOrStorageDetails()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        foreach (var failure in new Exception[] { new UnauthorizedAccessException("sensitive"), new IOException("sensitive") })
        {
            var client = new DesignClient(DateTimeOffset.MaxValue, failure);
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<StudioExplorer>(Parameters(client))).ToHtmlString());
            Assert.Contains(failure is IOException ? "Try again" : "Access unavailable", html);
            Assert.DoesNotContain("sensitive", html);
            Assert.DoesNotContain("IOrder", html);
        }
    }
}
