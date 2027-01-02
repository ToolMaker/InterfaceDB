// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Architecture;
using static InterfaceDB.Tools.Designer.Architecture.RelationshipKind;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class DesignerArchitectureTests
{
    private static async Task<SourceDesign> Example()
    {
        using var files = new DesignerFiles();
        files.Write("Shop.slnx", """
            <Solution>
              <Project Path="Api/Api.csproj" />
              <Project Path="App/App.csproj" />
            </Solution>
            """);
        files.Write("Api/Api.csproj", "<Project/>");
        files.Write("Api/Interfaces.cs", """
            namespace Shop;
            public interface IRecord { int Id { get; } }
            public interface IItem : IRecord { }
            public interface ILog { void Write(string msg); }
            public interface IStore { IItem Get(int id); }
            public interface IOrder
            {
                IItem Load(int id);
                IItem[] Items { get; }
                void Save(IItem item);
            }
            public interface ISolo { }
            """);
        files.Write("App/App.csproj", "<Project/>");
        files.Write("App/Order.cs", """
            using Shop;
            using Log = Shop.ILog;
            public partial class Order(IStore store, Log log) : IOrder
            {
                public IItem[] Items { get; } = [];
                public IItem Load(int id)
                {
                    log.Write("load");
                    return store.Get(id);
                }
                public void Save(IItem item) => log?.Write("save");
            }
            """);
        files.Write("App/More.cs", """
            using Shop;
            public partial class Order
            {
                private void Private() => log.Write("private");
                private class Child(ILog nestedLog) { void Trace() => nestedLog.Write("child"); }
            }
            """);
        files.Write("Tests/Shop.Tests.csproj", "<Project/>");
        files.Write("Tests/Test.cs", "public class Test(Shop.IOrder order) { void Run() => order.Load(19); }");
        return await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root);
    }

    [TestMethod]
    public async Task DesignerSource_BindsDirectionalRelationshipsToSourceAndActualImplementations()
    {
        var graph = (await Example()).Architecture;
        string Key(string name) => graph.Types.Single(t => t.Name == name).Id;
        ArchitectureEdge Edge(string from, string to, RelationshipKind kind) =>
            graph.Edges.Single(e => e.From == Key(from) && e.To == Key(to) && e.Kind == kind);
        Assert.AreEqual(9, graph.Types.Length);
        Assert.IsTrue(graph.Types.Any(t => t.Name == "ISolo"));
        Assert.AreEqual(1, Edge("IItem", "IRecord", Extends).Sites.Length);
        Assert.AreEqual(1, Edge("Order", "IOrder", Implements).Sites.Length);
        Assert.AreEqual(3, Edge("IOrder", "IItem", Uses).Sites.Length);
        Assert.AreEqual(1, Edge("Order", "ILog", Injects).Sites.Length);
        var load = Edge("Order", "IStore", Calls).Sites.Single();
        Assert.AreEqual(9, load.Source.Line);
        Assert.AreEqual("Order.cs", Path.GetFileName(load.Source.File));
        Assert.Contains("store.Get(id)", load.Source.Code);
        Assert.AreEqual(Key("IOrder"), load.ContractId);
        var logs = Edge("Order", "ILog", Calls).Sites;
        Assert.AreEqual(3, logs.Length);
        Assert.AreEqual(2, logs.Count(s => s.ContractId == Key("IOrder")));
        Assert.IsNull(logs.Single(s => s.Source.File.EndsWith("More.cs")).ContractId);
        Assert.IsNull(Edge("Order.Child", "ILog", Calls).Sites.Single().ContractId);
        Assert.IsFalse(graph.Edges.Any(e => e.From == Key("IStore") && e.To == Key("Order")));
    }

    [TestMethod]
    public async Task DesignerArchitecture_FiltersWithoutRescanningAndSeparatesPhysicalCallsFromInterfaceCalls()
    {
        var scan = await Example();
        var nav = new ArchitectureNavigation(scan);
        Assert.AreEqual(6, nav.InterfaceCount);
        Assert.AreEqual(3, nav.ProjectList.Length);
        var api = nav.ProjectList.Single(n => n.Name == "Api");
        var app = nav.ProjectList.Single(n => n.Name == "App");
        var fromApp = nav.Arrows.Single(a => a.From == app && a.To == api);
        Assert.IsNull(fromApp.SingleKind);
        Assert.IsTrue(fromApp.Connections.Any(c => c.Kind == Calls && c.From.Name == "Order"));
        nav.IncludeTests = false;
        Assert.AreEqual(2, nav.ProjectList.Length);
        nav.Only(Calls);
        Assert.AreEqual(3, nav.Connections.Length);
        Assert.IsTrue(nav.Connections.All(c => c.Kind == Calls));
        Assert.AreEqual(1, nav.Arrows.Length);
        Assert.AreEqual(Calls, nav.Arrows[0].SingleKind);
        var projectLinks = nav.Connections;
        nav.ListCurrent();
        Assert.AreEqual(ArchitectureLevel.Connections, nav.Location.Level);
        CollectionAssert.AreEquivalent(projectLinks.Select(c => (c.From.Id, c.To.Id, c.Kind)).ToArray(),
            nav.Connections.Select(c => (c.From.Id, c.To.Id, c.Kind)).ToArray());
        nav.Go(new(ArchitectureLevel.Interfaces));
        var order = nav.Nodes.Single(n => n.Name == "IOrder");
        nav.Open(order);
        Assert.AreEqual(2, nav.Arrows.Length);
        Assert.IsTrue(nav.Arrows.All(a => a.From == order));
        Assert.AreEqual(3, nav.Connections.SelectMany(c => c.Evidence).Count());
        Assert.IsTrue(nav.Connections.All(c => c.Evidence.All(e => e.Owner.Name == "Order")));
        nav.ByContract = false;
        Assert.IsEmpty(nav.Arrows);
        nav.ByContract = true;
        nav.ShowAll(true);
        Assert.IsTrue(nav.Arrows.Any(a => a.From.Name == "Order" && a.To.Name == "IOrder" && a.SingleKind == Implements));
        nav.InterfacePairs = true;
        Assert.IsTrue(nav.Connections.All(c => c.From.IsInterface && c.To.IsInterface));
        nav.ShowAll(false);
        Assert.IsEmpty(nav.Arrows);
        Assert.IsFalse(nav.AnyEnabled);
        nav.Toggle(Uses);
        Assert.AreEqual(Uses, nav.Arrows.Single().SingleKind);
        Assert.AreEqual("IItem", nav.Arrows.Single().To.Name);
        nav.Toggle(Calls);
        Assert.AreEqual(3, nav.Arrows.Length);
        nav.Move(-1);
        Assert.IsNull(nav.Focus);
        Assert.IsTrue(nav.CanForward);
        nav.Move(1);
        Assert.AreEqual("IOrder", nav.Focus?.Name);
        var restored = new ArchitectureNavigation(scan, nav);
        Assert.AreEqual("IOrder", restored.Focus?.Name);
        Assert.AreEqual(3, restored.Arrows.Length);
        Assert.IsFalse(restored.IncludeTests);
        Assert.IsTrue(restored.InterfacePairs);
    }

    [TestMethod]
    public async Task DesignerArchitecture_RestrictsSolutionProjectsAndKeepsUnlinkedTypesDiscoverable()
    {
        var scan = await Example();
        var nav = new ArchitectureNavigation(scan) { Solution = "Shop.slnx" };
        Assert.IsFalse(nav.Nodes.Any(n => n.Name == "Shop.Tests"));
        var api = nav.Nodes.Single(n => n.Name == "Api");
        nav.Go(new(ArchitectureLevel.Interfaces, Project: api.Project));
        Assert.AreEqual(6, nav.Nodes.Length);
        Assert.IsTrue(nav.Connections.All(c => c.From.Project == api.Project && c.To.Project == api.Project));
        nav.Only(Extends);
        Assert.AreEqual(2, nav.MapNodes.Length);
        nav.IncludeUnlinked = true;
        Assert.IsTrue(nav.MapNodes.Any(n => n.Name == "ISolo"));
        nav.Open(nav.MapNodes.Single(n => n.Name == "IOrder"));
        nav.ShowAll(true);
        Assert.IsTrue(nav.Connections.Any(c => c.From.Name == "Order"));
        Assert.IsFalse(nav.Connections.Any(c => c.From.Name == "Test"));
        nav.Open(nav.Arrows.Single(a => a.From.Name == "Order").From);
        Assert.IsNull(nav.Location.Project);
        Assert.AreEqual("Order", nav.Focus?.Name);
    }

    [TestMethod]
    public async Task DesignerArchitecture_ShowsTopLevelStatementsColumnsAndDuplicateProjectFolders()
    {
        using var files = new DesignerFiles();
        files.Write("Shop/Common/Common.csproj", "<Project/>");
        files.Write("Billing/Common/Common.csproj", "<Project/>");
        files.Write("Shop/Common/Program.cs", """
            ILog log = default!;
            log.Write(); log.Write();
            host.AddMemoryRepository<IRecord, Record>();
            """);
        files.Write("Billing/Common/Model.cs", """
            interface ILog { void Write(); }
            interface IRecord { }
            """);
        var nav = new ArchitectureNavigation(await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root));
        Assert.AreEqual(2, nav.ProjectList.Length);
        Assert.IsTrue(nav.ProjectList.Any(n => n.Name == "Common · Shop"));
        Assert.IsTrue(nav.ProjectList.Any(n => n.Name == "Common · Billing"));
        var site = nav.Connections.Single(c => c.Kind == Calls);
        Assert.IsTrue(site.From.TopLevel);
        Assert.AreEqual("Program.cs → ILog.Write()", site.Evidence[0].Site.Detail);
        Assert.AreEqual(2, site.Evidence.Select(e => e.Site.Column).Distinct().Count());
        Assert.AreEqual("IRecord", nav.Connections.Single(c => c.Kind == Repository).To.Name);
    }

    [TestMethod]
    public async Task DesignerArchitecture_HandlesMutualReferencesPartialTypesRecordsAndIncompleteCode()
    {
        using var files = new DesignerFiles();
        files.Write("Main.cs", """
            public interface IA { IB GetB(); }
            public interface IB { IA GetA(); }
            public partial class Implementer : IA
            {
                public IB GetB() => throw null;
            }
            public record Input(IA Value);
            public class Missing { public void Run() => unknown.GetB(); }
            """);
        files.Write("Second.cs", """
            public partial class Implementer
            {
                [Inject] public IB First { get; set; }
                public IA Forward() => First.GetA();
            }
            """);
        var scan = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root);
        var nav = new ArchitectureNavigation(scan);
        nav.Go(new(ArchitectureLevel.Interfaces));
        Assert.AreEqual(1, nav.Nodes.Count(i => i.Name == "Implementer"));
        Assert.IsFalse(nav.Nodes.Any(i => i.Name == "Missing"));
        Assert.IsTrue(nav.Connections.Any(e => e.From.Name == "Input" && e.Kind == Uses));
        Assert.AreEqual(1, nav.Connections.Count(e => e.Kind == Injects));
        var call = nav.Connections.Single(e => e.Kind == Calls);
        Assert.AreEqual("Implementer", call.From.Name);
        Assert.AreEqual("IB", call.To.Name);
        nav.InterfacePairs = true;
        Assert.AreEqual(2, nav.Arrows.Length);
        Assert.AreEqual(nav.Arrows[0].From.Key, nav.Arrows[1].To.Key);
        Assert.AreEqual(nav.Arrows[1].From.Key, nav.Arrows[0].To.Key);
    }

    [TestMethod]
    public async Task DesignerSource_DoesNotInventCallsOrCollapseDuplicateInterfaceNames()
    {
        using var files = new DesignerFiles();
        files.Write("Test.cs", """
            namespace Shop
            {
                public interface ILog { void Trace(); }
                public interface IA { void Run(); }
                public interface IB { void Run(); }
                public sealed class Concrete { public void Trace() { } }
                public class Service(ILog log, Concrete other) : IA, IB
                {
                    public void Run()
                    {
                        log.Trace();
                        other.Trace();
                        Missing.Trace();
                        var demo = "other.Trace()";
                    }
                }
            }
            namespace Second
            {
                public interface ILog { void Trace(); }
                public interface IDerived : ILog { void Test(Shop.ILog other) => other.Trace(); }
            }
            """);
        var graph = (await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root)).Architecture;
        var types = graph.Types.ToDictionary(t => t.Id);
        var calls = graph.Edges.Where(e => e.Kind == Calls).ToArray();
        Assert.AreEqual(2, calls.Length);
        Assert.IsTrue(calls.All(e => types[e.To].FullName == "Shop.ILog"));
        Assert.IsTrue(calls.All(e => e.Sites.Length == 1 && e.Sites[0].ContractId == null));
        Assert.AreEqual("Second.ILog", types[graph.Edges.Single(e => e.Kind == Extends).To].FullName);
    }

    [TestMethod]
    public async Task DesignerSource_RecognisesExplicitImplementationsRepositoryUsesAndStorageLinks()
    {
        using var files = new DesignerFiles();
        files.Write("Contract.cs", """
            interface IUser { int Id { get; } }
            interface IEvent { [StorageRelationship(typeof(IUser), nameof(IUser.Id))] int UserId { get; } }
            interface IBus { void Publish(IEvent message); }
            interface IRecorder { void Record(IEvent message); }
            class Recorder(IBus bus) : IRecorder
            {
                IRepository<IEvent> Events { get; }
                void IRecorder.Record(IEvent message) => bus.Publish(message);
                void Register() => services.AddRelationship<IEvent, IUser>(ev => ev.UserId, u => u.Id);
            }
            """);
        var graph = (await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(files.Root)).Architecture;
        var types = graph.Types.ToDictionary(t => t.Id);
        var relationship = graph.Edges.Single(e => e.Kind == Links);
        Assert.AreEqual(2, relationship.Sites.Length);
        Assert.AreEqual("IEvent", types[relationship.From].Name);
        Assert.AreEqual("IUser", types[relationship.To].Name);
        Assert.AreEqual("IEvent", types[graph.Edges.Single(e => e.Kind == Repository).To].Name);
        Assert.AreEqual("IRecorder", types[graph.Edges.Single(e => e.Kind == Calls).Sites.Single().ContractId!].Name);
    }
}
