// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer;
using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Architecture;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class DesignerNamespaceTests
{
    private static void Populate(DesignerFiles files)
    {
        files.Write("Store.slnx", """
            <Solution><Project Path="Services/Services.csproj"/><Project Path="Contracts/Contracts.csproj"/></Solution>
            """);
        files.Write("Contracts/Contracts.csproj", "<Project/>");
        files.Write("Contracts/Contracts.cs", """
            namespace Product
            {
                public interface IEntry { }
                namespace Data
                {
                    public interface IStore { void Save(); }
                    public interface IExtended : IStore { }
                    namespace Model { public record Row(IStore Owner); }
                }
                namespace Contracts { public interface IHandler { void Run(); } }
            }
            namespace ProductTools { public class Logger(Product.Data.IStore store) { public void Trace() => store.Save(); } }
            namespace product { public enum Flags { A, B } }
            namespace Utilities.Deep . Leaves { public delegate void Ready(); }
            namespace Empty { }
            """);
        files.Write("Services/Services.csproj", "<Project/>");
        files.Write("Services/Implementations.cs", """
            namespace Client.Services.Work
            {
                public class Handler(Product.Data.IStore store) : Product.Contracts.IHandler
                {
                    public void Run() => store.Save();
                }
            }
            namespace Product.Data { public class Store : IStore { public void Save() { } } }
            public class Outside { }
            """);
        files.Write("Tests/Store.Tests.csproj", "<Project/>");
        files.Write("Tests/Check.cs", """
            namespace Client.Services.Tests;
            class Check(Product.Data.IStore target) { public void Test() => target.Save(); }
            """);
    }

    private static async Task<DesignNavigation> Scan(DesignerFiles files, DesignNavigation? previous = null) =>
        new(await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root), previous);

    [TestMethod]
    public async Task FolderRoots_UseOnlyDeclarationsBelowTheChosenFolderAndResetOnSwitch()
    {
        using var files = new DesignerFiles();
        files.Write("Parent.cs", "namespace Parent.Systems; interface IParent {}");
        files.Write("App/Shell.cs", "using Sibling.Api; namespace Example.Shell; class Host {}");
        files.Write("App/Shared/A.cs", "namespace Example.Data; partial interface IStore {}");
        files.Write("App/Shared/More/B.cs", "namespace Example.Data; partial interface IStore {}");
        files.Write("App/UI/C.cs", "namespace Example { namespace View { class Page {} } }");
        files.Write("App/UI/D.cs", "namespace Widgets.Empty {}");
        files.Write("App/obj/Cache.cs", "namespace Generated; interface ICache {}");
        files.Write("App/Ignore.g.cs", "namespace Generated; interface IGenerated {}");
        files.Write("App/App.slnx", """<Solution><Project Path="../Sibling/Sibling.csproj" /></Solution>""");
        files.Write("Sibling/Sibling.csproj", "<Project/>");
        files.Write("Sibling/Other.cs", "namespace Sibling.Api; public interface IApi {}");
        files.Write("Sibling/App.cs", "namespace Example.Other; class Outside {}");

        var scanner = new CSharpSourceScanner(new SourceDiscovery());
        var parent = new DesignNavigation(await scanner.ScanAsync(files.Root));
        parent.Architecture.Browse("Example");
        parent.Architecture.SelectNamespace("Example", true);
        parent.Architecture.SelectNamespace("Sibling", true);
        var folder = Path.Combine(files.Root, "App");
        var app = new DesignNavigation(await scanner.ScanAsync(folder), parent);
        var nav = app.Architecture;
        CollectionAssert.AreEqual(new[] { "Example", "Widgets" }, nav.Tree.Roots.Select(n => n.Path).ToArray());
        Assert.IsNull(nav.Browsing);
        Assert.IsFalse(nav.CanBack);
        Assert.IsFalse(nav.ScopeActive);
        Assert.IsEmpty(nav.Arrows);
        Assert.IsNull(nav.Tree.Find("Example.Other"));
        CollectionAssert.AreEqual(new[] { "", "Shared", "UI" }, nav.Tree.Find("Example")!.Origins.Select(o => o.Folder).ToArray());
        Assert.AreEqual(Path.Combine("UI", "D.cs"), nav.Tree.Find("Widgets")!.Origins.Single().ExampleFile);
        nav.SelectNamespace("Example", true);
        var shared = new DesignNavigation(await scanner.ScanAsync(Path.Combine(folder, "Shared")), app);
        Assert.AreEqual("Example", shared.Architecture.Tree.Roots.Single().Path);
        Assert.AreEqual("Example.Data", shared.Architecture.Tree.Roots.Single().Children.Single().Path);
        Assert.IsFalse(shared.Architecture.ScopeActive);
        CollectionAssert.AreEqual(new[] { "", "More" }, shared.Architecture.Tree.Roots.Single().Origins.Select(o => o.Folder).ToArray());
        var separate = new ArchitectureNavigation(shared.Source, nav, initialLevel: ArchitectureLevel.Namespaces);
        Assert.IsFalse(separate.ScopeActive);
        Assert.IsNull(separate.Browsing);
    }

    [TestMethod]
    public async Task FolderRoots_RefreshOriginsWithProjectFiltersAndDiskChanges()
    {
        using var files = new DesignerFiles();
        files.Write("Core/Core.csproj", "<Project/>");
        files.Write("Tests/Core.Tests.csproj", "<Project/>");
        files.Write("App.slnx", """<Solution><Project Path="Core/Core.csproj" /></Solution>""");
        files.Write("Core/Types.cs", "namespace Product.Core; class Example {}");
        files.Write("Tests/Checks.cs", "namespace Product.Tests; class Check {}");
        files.Write("Tests/Extra.cs", "namespace Checks; interface ICheck {}");
        var design = await Scan(files);
        var nav = design.Architecture;
        Assert.AreEqual(2, nav.Tree.Find("Product")!.Origins.Length);
        nav.IncludeTests = false;
        Assert.AreEqual("Core", nav.Tree.Roots.Single().Origins.Single().Folder);
        nav.IncludeTests = true;
        nav.Solution = "App.slnx";
        Assert.AreEqual("Core", nav.Tree.Roots.Single().Origins.Single().Folder);
        nav.Browse("Product");
        nav.SelectNamespace("Product", true);
        files.Write("Core/Types.cs", "namespace NewName.Core; class Changed {}");
        var next = (await Scan(files, design)).Architecture;
        Assert.AreEqual("NewName", next.Tree.Roots.Single().Name);
        Assert.IsNull(next.Browsing);
        Assert.IsEmpty(next.SelectedNamespaces);
    }

    [TestMethod]
    public async Task NamespaceExplorer_BeginsWithRootsAndDrillsWithoutSelectingAnything()
    {
        using var files = new DesignerFiles();
        Populate(files);
        var nav = (await Scan(files)).Architecture;
        Assert.IsTrue(nav.Namespaces);
        CollectionAssert.AreEquivalent(new[] { "Client", "Product", "ProductTools", "product", "Utilities", "Empty" },
            nav.Tree.Roots.Select(b => b.Path).ToArray());
        Assert.AreSame(nav.Tree.Find(""), nav.Tree.Global);
        Assert.AreEqual("Global namespace", nav.Tree.Find("")!.FullName);
        Assert.AreEqual("Outside", nav.Tree.Find("")!.Direct.Single().Name);
        Assert.AreEqual(0, nav.Tree.Find("Empty")!.TypeCount);
        Assert.AreEqual("enum", nav.Tree.Find("product")!.Direct.Single().Kind);
        Assert.AreEqual("delegate", nav.Tree.Find("Utilities.Deep.Leaves")!.Direct.Single().Kind);
        nav.Browse("Product");
        CollectionAssert.AreEqual(new[] { "Contracts", "Data" }, nav.Browsing!.Children.Select(b => b.Name).ToArray());
        Assert.AreEqual("IEntry", nav.Browsing.Direct.Single().Name);
        nav.Browse("Product.Data");
        Assert.AreEqual(3, nav.Browsing!.Direct.Length);
        Assert.AreEqual(4, nav.Browsing.TypeCount);
        Assert.AreEqual("Model", nav.Browsing.Children.Single().Name);
        nav.Move(-1);
        Assert.AreEqual("Product", nav.Browsing?.Path);
        nav.Move(1);
        Assert.AreEqual("Product.Data", nav.Browsing?.Path);
        nav.Browse("Client.Services");
        CollectionAssert.AreEqual(new[] { "Client", "Services" }, nav.Tree.Trail(nav.Browsing?.Path).Select(b => b.Name).ToArray());
        Assert.IsFalse(nav.ScopeActive);
        Assert.IsEmpty(nav.Nodes);
        Assert.IsEmpty(nav.Arrows);
        Assert.IsEmpty(nav.Connections);
    }

    [TestMethod]
    public async Task NamespaceExplorer_CombinesBranchesWithoutPrefixCollisionsOrExternalEndpoints()
    {
        using var files = new DesignerFiles();
        Populate(files);
        var nav = (await Scan(files)).Architecture;
        nav.SelectNamespace("Product.Data", true);
        nav.Browse("Client");
        nav.Browse("Client.Services");
        nav.SelectNamespace("Client.Services.Work", true);
        Assert.IsFalse(nav.Includes("Product"));
        Assert.AreEqual(2, nav.Selections.Length);
        CollectionAssert.AreEquivalent(new[] { "Product.Data", "Product.Data.Model", "Client.Services.Work" },
            nav.Nodes.Select(n => n.NamespacePath).ToArray());
        var link = nav.Arrows.Single(a => a.From.Name == "Client.Services.Work" && a.To.Name == "Product.Data");
        Assert.IsTrue(link.Connections.Any(c => c.Kind == RelationshipKind.Calls && c.From.Name == "Handler"));
        Assert.IsTrue(link.Connections.Any(c => c.Kind == RelationshipKind.Injects));
        nav.SelectNamespace("Product", true);
        Assert.IsFalse(nav.Includes("ProductTools"));
        Assert.IsFalse(nav.Includes("product"));
        Assert.IsFalse(nav.Includes(""));
        Assert.IsTrue(nav.Includes("Product.Contracts"));
        Assert.AreEqual(2, nav.Selections.Length);
        Assert.AreEqual(1, nav.Connections.Count(c => c.Kind == RelationshipKind.Calls));
        Assert.AreEqual(1, nav.Connections.Single(c => c.Kind == RelationshipKind.Calls).Evidence.Length);
        nav.SelectNamespace("Product.Data", false);
        Assert.AreEqual(BranchCheck.Mixed, nav.Check(nav.Tree.Find("Product")!));
        Assert.AreEqual(BranchCheck.Off, nav.Check(nav.Tree.Find("Product.Data")!));
        Assert.IsFalse(nav.Includes("Product.Data.Model"));
        Assert.IsTrue(nav.Includes("Product.Contracts"));
        Assert.IsTrue(nav.Includes("Client.Services.Work"));
        Assert.IsFalse(nav.Connections.Any(c => c.To.Namespace == "Product.Data"));
        nav.SelectNamespace("Product.Data", true, directOnly: true);
        Assert.IsTrue(nav.Includes("Product.Data"));
        Assert.IsFalse(nav.Includes("Product.Data.Model"));
        Assert.AreEqual(BranchCheck.Mixed, nav.Check(nav.Tree.Find("Product.Data")!));
        nav.SelectNamespace("Product.Data", true);
        Assert.AreEqual(BranchCheck.On, nav.Check(nav.Tree.Find("Product")!));
        nav.SelectNamespace("Product", false);
        Assert.AreEqual("Client.Services.Work", nav.SelectedNamespaces.Single().Path);
        Assert.IsFalse(nav.NamespaceMap);
        Assert.AreEqual("Handler", nav.Nodes.Single().Name);
        Assert.IsEmpty(nav.Connections);
        nav.ClearNamespaces();
        Assert.IsEmpty(nav.Nodes);
        Assert.IsEmpty(nav.Arrows);
    }

    [TestMethod]
    public async Task NamespaceExplorer_GroupsByCheckedDepthAndRetainsAllCrossBranchEvidence()
    {
        using var files = new DesignerFiles();
        Populate(files);
        var nav = (await Scan(files)).Architecture;
        nav.SelectNamespace("Product", true);
        nav.SelectNamespace("Client", true);
        Assert.IsTrue(nav.CanGroupBranches);
        var arrows = nav.Arrows;
        nav.Browse("Product.Data");
        Assert.AreSame(arrows, nav.Arrows);
        nav.Move(-1);
        Assert.AreSame(arrows, nav.Arrows);
        var cross = nav.Connections.Where(c => c.From.Namespace.StartsWith("Client.", StringComparison.Ordinal)).ToArray();
        Assert.AreEqual(5, cross.Length);
        nav.GroupBranches = true;
        Assert.AreEqual(2, nav.Nodes.Length);
        Assert.AreEqual(4, nav.Nodes.Single(n => n.Name == "Product").NamespaceCount);
        Assert.AreEqual(2, nav.Nodes.Single(n => n.Name == "Client").NamespaceCount);
        nav.BetweenNamespaces = true;
        var arrow = nav.Arrows.Single();
        Assert.AreEqual("Client", arrow.From.Name);
        Assert.AreEqual("Product", arrow.To.Name);
        Assert.AreEqual(cross.Length, arrow.Connections.Length);
        nav.SelectNamespace("Product.Data.Model", false);
        Assert.AreEqual(2, nav.Selections.Length);
        Assert.AreEqual(2, nav.Nodes.Length);
        var partial = nav.Selections.Single(p => p.Branch.Path == "Product");
        Assert.IsTrue(partial.Partial);
        Assert.AreEqual(3, partial.Members.Length);
        Assert.IsFalse(partial.Members.Contains("Product.Data.Model"));
        Assert.AreEqual(3, nav.Nodes.Single(n => n.Name == "Product").NamespaceCount);
        nav.SelectNamespace("Product.Data.Model", true);
        Assert.IsFalse(nav.Selections.Single(p => p.Branch.Path == "Product").Partial);
        nav.Open(arrow.From);
        Assert.AreEqual(cross.Length, nav.Connections.Length);
        nav.ListCurrent();
        Assert.AreEqual(cross.Length, nav.Connections.Length);
        nav.Browse("Client.Services");
        nav.SelectNamespace("Client", false);
        nav.SelectNamespace("Client.Services.Work", true);
        Assert.IsTrue(nav.Selections.Any(x => x.Branch.Path == "Client.Services.Work"));
        Assert.AreEqual(2, nav.Nodes.Length);
        Assert.AreEqual("Client.Services.Work", nav.Arrows.Single().From.Name);
        nav.GroupBranches = false;
        Assert.IsTrue(nav.Connections.Any(c => c.From.Namespace == "Product.Data.Model"));
        Assert.IsTrue(nav.Connections.All(c => c.From.Namespace != c.To.Namespace));
    }

    [TestMethod]
    public async Task NamespaceExplorer_RestrictsFocusedEvidenceTypeAndProjectMapsToCheckedNamespaces()
    {
        using var files = new DesignerFiles();
        Populate(files);
        var nav = (await Scan(files)).Architecture;
        nav.SelectNamespace("Product.Data", true);
        nav.SelectNamespace("Client.Services.Work", true);
        nav.BetweenNamespaces = true;
        Assert.IsTrue(nav.Connections.All(c => c.From.Namespace != c.To.Namespace));
        Assert.AreEqual(0, nav.InternalCount);
        nav.Open(nav.Nodes.Single(n => n.NamespacePath == "Product.Data"));
        Assert.AreEqual("Product.Data", nav.Browsing?.Path);
        Assert.IsTrue(nav.Focus?.IsNamespace);
        var links = nav.Connections.Select(c => (c.From.Id, c.To.Id, c.Kind)).ToArray();
        Assert.AreEqual(3, links.Length);
        nav.ListCurrent();
        CollectionAssert.AreEquivalent(links, nav.Connections.Select(c => (c.From.Id, c.To.Id, c.Kind)).ToArray());
        nav.Go(new(ArchitectureLevel.Projects));
        Assert.AreEqual(2, nav.ProjectList.Length);
        nav.Go(new(ArchitectureLevel.Interfaces));
        Assert.IsFalse(nav.Nodes.Any(n => n.Name is "Check" or "Logger" or "IHandler"));
        nav.Open(nav.Nodes.Single(n => n.Name == "IStore"));
        Assert.IsTrue(nav.Connections.All(c => nav.Includes(c.From.Namespace) && nav.Includes(c.To.Namespace)));
        Assert.IsTrue(nav.Connections.All(c => c.From.Namespace != c.To.Namespace));
        Assert.AreEqual("Handler", nav.Connections.Single(c => c.Kind == RelationshipKind.Calls).From.Name);
        nav.SelectNamespace("Product.Contracts", true);
        var call = nav.Connections.Single(c => c.Kind == RelationshipKind.Calls);
        Assert.AreEqual("IHandler", call.From.Name);
        Assert.AreEqual("Handler", call.Evidence.Single().Owner.Name);
        nav.SelectNamespace("Client", false);
        Assert.IsFalse(nav.Connections.Any(c => c.Kind == RelationshipKind.Calls));
        Assert.IsFalse(nav.Connections.Any(c => c.Evidence.Any(e => e.Owner.Name == "Handler")));
        nav.ClearNamespaces();
        Assert.IsFalse(nav.BetweenNamespaces);
        Assert.IsTrue(nav.Connections.Any(c => c.From.Name == "Logger"));
    }

    [TestMethod]
    public async Task NamespaceExplorer_FiltersProjectsAndKeepsChoicesOnRescanIncludingNewDescendants()
    {
        using var files = new DesignerFiles();
        Populate(files);
        var design = await Scan(files);
        var nav = design.Architecture;
        nav.Browse("Client.Services");
        nav.SelectNamespace("Client", true);
        nav.SelectNamespace("Product", true);
        nav.SelectNamespace("Product.Data.Model", false);
        nav.IncludeTests = false;
        Assert.IsNull(nav.Tree.Find("Client.Services.Tests"));
        Assert.IsFalse(nav.Connections.Any(c => c.From.Name == "Check"));
        nav.IncludeTests = true;
        Assert.IsTrue(nav.SelectedNamespaces.Any(n => n.Path == "Client.Services.Tests"));
        nav.Solution = "Store.slnx";
        Assert.IsFalse(nav.SelectedNamespaces.Any(n => n.Path == "Client.Services.Tests"));
        nav.BetweenNamespaces = true;
        nav.Only(RelationshipKind.Calls);
        files.Write("Services/New.cs", "namespace Client.New; class Another { }");
        files.Write("Services/Excluded.cs", "namespace Product.Data.Model.Excluded; class Another { }");
        var next = (await Scan(files, design)).Architecture;
        Assert.AreEqual("Client.Services", next.Browsing?.Path);
        Assert.AreEqual("Store.slnx", next.Solution);
        Assert.IsTrue(next.Includes("Client.New"));
        Assert.IsFalse(next.Includes("Product.Data.Model.Excluded"));
        Assert.IsTrue(next.BetweenNamespaces);
        Assert.IsTrue(next.Enabled(RelationshipKind.Calls));
        Assert.IsFalse(next.Enabled(RelationshipKind.Uses));
        Assert.AreEqual("Handler", next.Connections.Single().From.Name);
        next.ClearNamespaces();
        next.Solution = "";
        next.SelectNamespace("Client.Services.Tests", true);
        next.IncludeTests = false;
        Assert.IsTrue(next.ScopeActive);
        Assert.IsEmpty(next.Nodes);
        Assert.IsEmpty(next.Connections);
        next.IncludeTests = true;
        Assert.AreEqual("Check", next.Nodes.Single().Name);
    }

    [TestMethod]
    public async Task NamespaceExplorer_SeparatesTheGlobalNamespaceAndWorksWithoutInterfaces()
    {
        using var files = new DesignerFiles();
        files.Write("Main.cs", "Console.WriteLine(1); class Outside {}");
        files.Write("First.cs", "namespace Outer; class Service {}");
        files.Write("Other.cs", "namespace Outer.Inner; enum Status { Ready }");
        files.Write("More.cs", "namespace Other; record Record(int Id);");
        var design = await Scan(files);
        Assert.IsEmpty(design.Source.Interfaces);
        Assert.IsTrue(design.Source.Architecture.HasContent);
        var nav = design.Architecture;
        CollectionAssert.AreEqual(new[] { "Other", "Outer" }, nav.Tree.Roots.Select(n => n.Path).ToArray());
        Assert.AreEqual(2, nav.Tree.Global!.TypeCount);
        nav.SelectNamespace("", true);
        Assert.AreEqual(2, nav.Nodes.Length);
        Assert.IsTrue(nav.Nodes.Any(n => n.Type?.TopLevel == true));
        Assert.IsFalse(nav.Includes("Outer"));
        nav.SelectNamespace("Outer", true);
        nav.SelectNamespace("", false);
        Assert.IsTrue(nav.Includes("Outer.Inner"));
        Assert.AreEqual(2, nav.SelectedNamespaces.Length);
        Assert.AreEqual(2, nav.MapNodes.Length);
        Assert.IsEmpty(nav.Connections);
        nav.Go(new(ArchitectureLevel.Interfaces));
        CollectionAssert.AreEquivalent(new[] { "Service", "Status" }, nav.Nodes.Select(n => n.Name).ToArray());
    }
}
