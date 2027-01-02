// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer;
using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Architecture;
using InterfaceDB.Tools.Designer.Editing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class DesignerViewTests
{
    private sealed class LocalPlatform : IDesignerPlatform
    {
        public bool CanBrowse => true;
        public bool StartInArchitecture => true;
        public string? InitialPath => null;
        public IReadOnlyList<string> Recent => ["Projects/One.slnx"];
        public Task<string?> PickFolderAsync() => throw new AssertFailedException();
        public Task<string?> PickProjectAsync() => throw new AssertFailedException();
        public Task CopyAsync(string text) => throw new AssertFailedException();
        public void Remember(string path) => throw new AssertFailedException();
        public void Forget(string path) => throw new AssertFailedException();
    }

    private sealed class TestViewport : IDesignViewport
    {
        public ValueTask<int> FitAsync(ElementReference canvas) => new(100);
        public ValueTask RevealAsync(ElementReference results) => ValueTask.CompletedTask;
    }

    private static async Task<string> Render<T>(params (string Key, object Value)[] parameters) where T : IComponent
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<IDesignerPlatform, LocalPlatform>()
            .AddSingleton<IDesignViewport, TestViewport>()
            .AddSingleton<ISourceDiscovery, SourceDiscovery>()
            .AddSingleton<ISourceScanner, CSharpSourceScanner>()
            .AddSingleton<ICodeHighlighter, CSharpHighlighter>()
            .AddSingleton<IDraftLanguage, CSharpDraftLanguage>()
            .AddSingleton<IDraftWriter, DraftWriter>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        var values = ParameterView.FromDictionary(parameters.ToDictionary(x => x.Key, x => (object?)x.Value));
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<T>(values)).ToHtmlString());
    }

    [TestMethod]
    public async Task Start_OffersSourceAndDesignWithoutNeedingHostAuthentication()
    {
        var html = await Render<DesignerWorkspace>();
        foreach (var term in new[] { "Interface DB Designer", "Open your C# interfaces", "Open folder", "Open solution or project",
            "One.slnx", "Explore the sample", "New interface" }) Assert.Contains(term, html);
        Assert.DoesNotContain("Connect to a workspace", html);
        Assert.Contains("Powered by ", html);
        Assert.Contains("href=\"https://github.com/ToolMaker/InterfaceDB\"", html);
        Assert.AreEqual(2, html.Split("Powered by ").Length);
        Assert.Contains("Connect to a workspace", await Render<DesignerWorkspace>(("HasProfiles", true)));
    }

    [TestMethod]
    public async Task ArchitectureStart_WaitsForAnExplicitSourceAndShowsNoPreviousPaths()
    {
        var home = await Render<DesignerWorkspace>(("OpenInitialSource", true));
        Assert.Contains("Generate namespace roots", home);
        Assert.Contains("Choose folder", home);
        Assert.Contains("Generate roots", home);
        Assert.Contains("Or paste a local path", home);
        Assert.DoesNotContain("One.slnx", home);
        Assert.DoesNotContain("Open namespace ", home);
    }

    [TestMethod]
    public async Task Architecture_DisplaysTheActualFolderAndRelativeOriginsEvenWithoutInterfaces()
    {
        using var files = new DesignerFiles();
        var scanner = new CSharpSourceScanner(new SourceDiscovery());
        var empty = new DesignNavigation(await scanner.ScanAsync(files.Root)) { View = "Architecture" };
        var blank = await Render<InterfaceBrowser>(("Nav", empty));
        Assert.Contains("No C# namespaces or declarations found", blank);
        Assert.Contains("Change folder", blank);
        Assert.DoesNotContain("Open namespace ", blank);
        files.Write("Core/Code.cs", "namespace Shop.Orders; class Order {}");
        files.Write("Run.cs", "Console.WriteLine(1);");
        var design = new DesignNavigation(await scanner.ScanAsync(files.Root), empty);
        var html = await Render<InterfaceBrowser>(("Nav", design));
        Assert.Contains("Source folder", html);
        Assert.Contains(files.Root, html);
        Assert.Contains("Change folder", html);
        Assert.Contains("Open namespace Shop\"", html);
        Assert.Contains("1 root · 1 namespace · 2 declarations", System.Net.WebUtility.HtmlDecode(html));
        Assert.Contains("No namespace declaration", html);
        Assert.Contains(Path.Combine("Core", "Code.cs"), html);
        Assert.Contains(">Core<", html);
        Assert.DoesNotContain("idb-architecture-map", html);
    }

    [TestMethod]
    public async Task Browser_ShowsStoredContractDiagramInspectorAndLocations()
    {
        using var tree = new DesignerFiles();
        tree.Write("Shop.csproj", "<Project />");
        tree.Write("Shop.slnx", """<Solution><Project Path="Shop.csproj"/></Solution>""");
        tree.Write("Order.cs", """
            [StorageScope(VersionTag = "3.2.0"), SearchIndex]
            interface IOrder { string Description {get;} }
            class Order : IOrder { }
            """);
        var source = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(tree.Root);
        var html = await Render<InterfaceBrowser>(("Nav", new DesignNavigation(source)));
        foreach (var term in new[] { "Shop.slnx", "IOrder", "v3.2.0", "Description", "Architecture", "C# source", "Edit draft", "Compare",
            "Implementation", "Inspector", "Order.cs", "View declaration", "Read only", "Fit diagram to view" })
            Assert.Contains(term, html);
        Assert.DoesNotContain("@Contract.", html);
        var summary = await Render<ScanSummary>(("Source", source));
        Assert.Contains("Explore a solution", summary);
        Assert.Contains("Shop.slnx", summary);
        Assert.Contains("No read or parse issues", summary);
    }

    [TestMethod]
    public async Task Architecture_RendersMapLayersFocusEvidenceAndEmptyChoices()
    {
        using var tree = new DesignerFiles();
        tree.Write("Api/Api.csproj", "<Project />");
        tree.Write("Api/Interfaces.cs", """
            interface IValue {}
            interface IService { void Fetch(); }
            interface IProcessor : IValue { void Run(); }
            """);
        tree.Write("Client/Client.csproj", "<Project />");
        tree.Write("Client/Processor.cs", """
            class Processor(IService service) : IProcessor
            {
                public void Run() => service.Fetch(); // <markup>
            }
            """);
        var scan = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(tree.Root);
        var nav = new DesignNavigation(scan) { View = "Architecture" };
        var options = new (string, object)[] { ("Nav", nav) };
        var roots = await Render<InterfaceBrowser>(options);
        Assert.Contains("Namespace explorer", roots);
        Assert.Contains("Open namespace Global namespace", roots);
        Assert.DoesNotContain("idb-architecture-map", roots);
        nav.Architecture.Go(new(ArchitectureLevel.Projects));
        var projects = await Render<InterfaceBrowser>(options);
        foreach (var label in new[] { "Projects", "Interfaces", "Connections", "Select all relationships",
            "Only Implements", "Only Extends", "Only Uses", "Only Calls", "Only Injection", "Only Repository", "Only Storage link",
            "Fit map to view", "Project map", "Focus Project Api", "Focus Project Client", "idb-architecture-map" })
            Assert.Contains(label, projects);
        Assert.DoesNotContain("Edit draft", projects);
        var state = nav.Architecture;
        state.OpenType(scan.Interfaces.Single(i => i.Name == "IProcessor").Id);
        var focus = await Render<InterfaceBrowser>(options);
        Assert.Contains("Focus Processor", focus);
        Assert.Contains("Focus IValue", focus);
        Assert.Contains("Focus IService", focus);
        Assert.Contains("Open design", focus);
        Assert.Contains("Previous map", focus);
        state.InterfacePairs = true;
        state.Only(RelationshipKind.Implements);
        Assert.Contains("Include concrete types", await Render<InterfaceBrowser>(options));
        state.InterfacePairs = false;
        state.Only(RelationshipKind.Calls);
        var calls = await Render<InterfaceBrowser>(options);
        Assert.DoesNotContain("Focus IValue", calls);
        Assert.Contains("Focus IService", calls);
        state.ListCurrent();
        var evidence = await Render<InterfaceBrowser>(options);
        Assert.Contains("Search connections", evidence);
        Assert.Contains("via Processor", evidence);
        Assert.Contains("Processor.cs", evidence);
        Assert.Contains("Fetch()", evidence);
        Assert.DoesNotContain("<markup>", evidence);
        state.ShowAll(false);
        var empty = await Render<InterfaceBrowser>(options);
        Assert.Contains("No relationships selected", empty);
        Assert.Contains("Show all relationships", empty);
    }

    [TestMethod]
    public async Task Architecture_MapsOnlyCheckedNamespaceBranchesWithIndependentDrillDown()
    {
        using var files = new DesignerFiles();
        files.Write("Store.cs", "namespace Shop.Data; interface IStore { void Save(); }");
        files.Write("Model.cs", "namespace Shop.Data.Model; class Data { }");
        files.Write("Web.cs", "namespace App.Web; class Page(Shop.Data.IStore store) { public void Save() => store.Save(); }");
        var scan = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root);
        var design = new DesignNavigation(scan) { View = "Architecture" };
        var options = new (string, object)[] { ("Nav", design) };
        var nav = design.Architecture;
        var home = await Render<InterfaceBrowser>(options);
        Assert.Contains("Open namespace Shop\"", home);
        Assert.Contains("Open namespace App\"", home);
        Assert.DoesNotContain("Open namespace Shop.Data", home);
        Assert.DoesNotContain("idb-architecture-map", home);
        nav.Browse("Shop.Data");
        var direct = await Render<InterfaceBrowser>(options);
        Assert.Contains("Open namespace Shop.Data.Model", direct);
        Assert.Contains("Include this level", direct);
        Assert.Contains("Open design for Shop.Data.IStore", direct);
        Assert.DoesNotContain("Model.cs", direct);
        Assert.DoesNotContain("idb-architecture-map", direct);
        nav.SelectNamespace("Shop.Data", true, directOnly: true);
        var one = await Render<InterfaceBrowser>(options);
        Assert.Contains("Type map", one);
        Assert.Contains("aria-checked=\"mixed\"", one);
        Assert.Contains("Focus Interface IStore", one);
        nav.Browse(null);
        nav.SelectNamespace("App.Web", true);
        var both = await Render<InterfaceBrowser>(options);
        Assert.Contains("Namespace map", both);
        Assert.Contains("Focus Namespace App.Web", both);
        Assert.Contains("Focus Namespace Shop.Data", both);
        Assert.DoesNotContain("Focus Namespace Shop.Data.Model", both);
        Assert.Contains("Between namespaces only", both);
        Assert.Contains("data-start=", both);
        Assert.Contains("Inspect 2 relationships from App.Web to Shop.Data", both);
        Assert.Contains("Clear namespace selection", both);
        nav.Open(nav.Nodes.Single(n => n.NamespacePath == "Shop.Data"));
        var focus = await Render<InterfaceBrowser>(options);
        Assert.Contains("Inspect App.Web to Shop.Data", focus);
        Assert.Contains("Browse namespace", focus);
        nav.ListCurrent();
        var links = await Render<InterfaceBrowser>(options);
        Assert.Contains("Shop.Data.IStore", links);
        Assert.Contains("App.Web.Page", links);
    }

    [TestMethod]
    public async Task Architecture_GroupedNamespaceMapShowsBothDirectionsAndPartialBranchCounts()
    {
        using var files = new DesignerFiles();
        files.Write("Api.cs", "namespace Api.Core; interface IStore { Web.IClient Query(); }");
        files.Write("Reports.cs", "namespace Api.Reports; interface IReports { }");
        files.Write("Internal.cs", "namespace Api.Reports.Internal; interface IPrivate { }");
        files.Write("Web.cs", "namespace Web; interface IClient { Api.Core.IStore Save(); }");
        var source = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root);
        var design = new DesignNavigation(source) { View = "Architecture" };
        var nav = design.Architecture;
        nav.SelectNamespace("Api", true);
        nav.SelectNamespace("Web", true);
        nav.SelectNamespace("Api.Reports.Internal", false);
        nav.GroupBranches = true;
        var html = await Render<InterfaceBrowser>(("Nav", design));
        Assert.Contains("Group by selected branch", html);
        Assert.Contains("Between branches only", html);
        Assert.Contains("2 of 3 namespaces", html);
        Assert.Contains("Inspect 1 relationship from Api to Web", html);
        Assert.Contains("Inspect 1 relationship from Web to Api", html);
        Assert.DoesNotContain("Focus Namespace Api.Reports.Internal", html);
    }

    [TestMethod]
    public async Task Compare_PrefersLatestPriorVersionAndDisplaysAttributeChanges()
    {
        using var tree = new DesignerFiles();
        tree.Write("First.cs", """namespace One; [StorageScope(VersionTag = "1.0.0")] interface IAccount { }""");
        tree.Write("Second.cs", """namespace Two; [StorageScope(VersionTag = "1.1.0")] interface IAccount { int Points {get;} }""");
        tree.Write("Third.cs", """namespace Three; [StorageScope(VersionTag = "1.2.0"), SearchIndex] interface IAccount { int Points {get;} }""");
        var source = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(tree.Root);
        var current = source.Interfaces.Single(i => i.Namespace == "Three");
        var html = await Render<ComparePane>(("Current", current), ("Interfaces", source.Interfaces));
        Assert.Contains("Open IAccount v1.1.0", html);
        Assert.Contains("Interface changes", html);
        Assert.Contains("SearchIndex", html);
        Assert.Contains("1 changed", html);
    }

    [TestMethod]
    public async Task Editor_OffersStructuredEditingPreviewAndExplicitCreateOnlyExport()
    {
        var html = await Render<DraftEditor>(("InitialCode", new CSharpDraftLanguage().New("Shop")));
        foreach (var term in new[] { "IRecord.cs", "Shop", "v1.0.0", "Edit Id", "Add property", "Edit C#", "Undo",
            "Redo", "Copy C#", "Save new file", "Originals protected" }) Assert.Contains(term, html);
        Assert.DoesNotContain("Create file", html);
        var invalid = await Render<DraftEditor>(("InitialCode", "interface IOrder {"));
        Assert.Contains("Check the C# draft", invalid);
    }

    [TestMethod]
    public async Task CodePane_EncodesSourcePreservesLineNumbersAndHighlightsAField()
    {
        var html = await Render<CodePane>(("Code", "// <script>alert(1)</script>\r\ninterface IExample { }"),
            ("FirstLine", 31), ("Highlight", 32));
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains(">31<", html);
        Assert.Contains(">32<", html);
        Assert.Contains("d-code-line highlight", html);
        Assert.Contains("d-keyword", html);
    }
}
