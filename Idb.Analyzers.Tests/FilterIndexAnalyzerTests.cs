// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Tools.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace InterfaceDB.Development.Tests.Tools.Analyzers;

[TestClass]
public sealed class FilterIndexAnalyzerTests
{
    [TestMethod]
    [DataRow("repo.QueryAsync(x => x.Note != null);")]
    [DataRow("repo.QueryManyAsync(x => x.Score > 1 && x.Note.Length > 0);")]
    [DataRow("repo.QueryFirstAsync(x => x.Note == name || x.Score > 1);")]
    [DataRow("repo.QuerySingleAsync(x => name.Contains(x.Note));")]
    [DataRow("repo.QuerySingleOrDefaultAsync(x => x.Note == x.Name);")]
    [DataRow("repo.SearchFirstAsync(x => x.Note != null);")]
    [DataRow("repo.SearchManyAsync<IChild>(x => x.Note != null);")]
    [DataRow("concrete.SearchManyAsync(x => x.Note != null);")]
    [DataRow("manager.QueryAsync(x => x.Note != null);")]
    [DataRow("manager.SearchAsync(x => x.Note != null);")]
    [DataRow("manager.ExplainSearch(x => x.Note != null);")]
    [DataRow("link.JoinAsync(targetFilter: x => x.Note != null);")]
    [DataRow("link.Source.Where(x => x.Note != null);")]
    [DataRow("link.Target.Where(x => x.Note != null);")]
    [DataRow("events.SubscribeChanged(_ => default, x => x.Note != null);")]
    [DataRow("Expression<Func<IRow,bool>> test = x => x.Note == name; repo.SearchManyAsync(test);")]
    [DataRow("repo.SearchManyAsync(Test);")]
    public async Task DiagnosticUsesActualApiAndHighlightsMissingProperty(string code)
    {
        var diagnostics = await Analyze(code);
        Assert.HasCount(1, diagnostics);
        var issue = diagnostics.Single();
        Assert.AreEqual(FilterIndexAnalyzer.DiagnosticId, issue.Id);
        Assert.AreEqual(DiagnosticSeverity.Error, issue.Severity);
        Assert.Contains("Property 'Note' is not defined as a filter index", issue.GetMessage());
        Assert.AreEqual("Note", issue.Location.SourceTree!.GetText().ToString(issue.Location.SourceSpan));
    }

    [TestMethod]
    public async Task DoesNotAuthorizeLaterTermsByTheFirstIndex()
    {
        var issues = await Analyze("""
            repo.QueryManyAsync(x => x.Score > 0 && (x.Address.Private || x.Note != null));
            repo.QueryFirstAsync(x => x.BadMode > 2);
            repo.QueryFirstAsync(x => x.Fake);
            repo.QueryFirstAsync(x => ((IOther)x).Name != null);
            repo.QueryFirstAsync(x => x.Blob.Length > 1);
            scoped.SearchManyAsync(x => x.Excluded || x.Secret != null);
            """);
        Assert.HasCount(8, issues);
        Assert.IsTrue(issues.All(item => item.Id == FilterIndexAnalyzer.DiagnosticId));
        Assert.IsTrue(issues.Any(item => item.GetMessage().Contains("Address.Private", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task DerivedScopeCanOptOutOfImplicitBaseIndexes()
    {
        var issues = await Analyze("""
            optOut.QueryManyAsync(x => x.Inherited > 0 && x.Explicit > 0);
            repo.QueryManyAsync(x => x.Name == nameof(x.Note));
            """);
        Assert.HasCount(1, issues);
        Assert.Contains("Property 'Inherited' is not defined as a filter index", issues[0].GetMessage());
    }

    [TestMethod]
    public async Task WholeObjectEscapeMustMoveToResponse()
    {
        var issues = await Analyze("repo.QueryManyAsync(x => Local(x));");
        Assert.HasCount(1, issues);
        Assert.AreEqual(FilterIndexAnalyzer.OpaqueDiagnosticId, issues[0].Id);
    }

    [TestMethod]
    public async Task GenericRepositoriesCannotPassWholeRowsToAnOpaqueMapper()
    {
        var issues = await Analyze("""
            static void LookUp<T>(IRepository<T> source, Func<T,string> getKey)
                where T : class, IStoredContract<T>
            {
                source.QueryFirstAsync(row => getKey(row) == "one");
                source.QueryManyAsync(_ => true).Where(row => getKey(row) == "one");
            }
            """);
        Assert.HasCount(1, issues);
        Assert.AreEqual(FilterIndexAnalyzer.OpaqueDiagnosticId, issues.Single().Id);
    }

    [TestMethod]
    public async Task SupportsScopesCapturesNullableFieldsAndClientLinq()
    {
        var issues = await Analyze("""
            var captured = new { Note = name };
            Expression<Func<IRow,bool>> test = x => x.Name == captured.Note && x.Score.HasValue;
            repo.QueryManyAsync(test).Where(x => x.Note == name).Where(Local);
            repo.SearchManyAsync(x => x.Address.City.Length > 1 && x.Tenant == "one");
            scoped.QueryManyAsync(x => x.Id > 2);
            repo.QueryFirstAsync<IChild>(x => x.Grade == 1);
            repo.QueryManyAsync(_ => true).Where(x => x.Note != "anything");
            link.JoinAsync(x => x.Score > 0, x => x.Name == "one").Where(pair => pair.Source.Note != null);
            manager.QueryAsync(x => x.Score.Value > 0);
            new Different().QueryManyAsync(x => x.Note == name);
            """);
        Assert.IsEmpty(issues, string.Join("\n", issues));
    }

    [TestMethod]
    public async Task ProtectedIndexWarnsOnceAndRequiresExplicitConsent()
    {
        var enabled = await Analyze("scoped.QueryManyAsync(x => x.Secret == name);",
            "[EncryptedStorageField(AllowSearchIndex = true), SearchIndex]");
        Assert.AreEqual(1, enabled.Length);
        Assert.AreEqual(FilterIndexAnalyzer.ProtectedDiagnosticId, enabled.Single().Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, enabled.Single().Severity);
        var denied = await Analyze("scoped.QueryManyAsync(x => x.Secret == name);", "[EncryptedStorageField, SearchIndex]");
        CollectionAssert.AreEquivalent(new[] { "IDB006", "IDB008" }, denied.Select(d => d.Id).ToArray());
        var broad = await Analyze("scoped.QueryManyAsync(x => x.Secret == name);", "[EncryptedStorageField(AllowSearchIndex = true)]");
        Assert.AreEqual("IDB006", broad.Single().Id);
    }

    [TestMethod]
    public async Task MultiIndexChecksOnlyTheRequestedModeAndSharedFilter()
    {
        var valid = await Analyze("""
            var request = new MultiIndexQuery<IChild>().Where(x => x.Tenant == name)
                .Exact(x => x.Name, name).FullText(x => x.Text, name).Vector(x => x.Text, name);
            """);
        Assert.IsEmpty(valid, string.Join("\n", valid));
        var invalid = await Analyze("""
            var request = new MultiIndexQuery<IRow>().Where(x => x.Note == name)
                .Exact(x => x.Text, name).Vector(x => x.Name, name).FullText(x => x.Note, name)
                .FullText(x => x.Address.City, name).Exact(x => x.Name.ToLower(), name);
            repo.QueryManyAsync(x => x.Text == name);
            """);
        Assert.AreEqual(5, invalid.Count(d => d.Id == FilterIndexAnalyzer.SearchModeDiagnosticId));
        Assert.AreEqual(2, invalid.Count(d => d.Id == FilterIndexAnalyzer.DiagnosticId));
        Assert.AreEqual(7, invalid.Length);
    }

    [TestMethod]
    public async Task PageExpressionsValidateModesBranchesAndEligibility()
    {
        var valid = await Analyze("""
            repo.QueryPageAsync(filter: x => x.Score > 1, match: x => x.Text.SimilarTo(name, 2) || x.Text.FullText(name));
            repo.QueryPageAsync(branches: [x => x.Text.FullText(name), x => x.Name == name]);
            repo.QuerySingleAsync(x => x.Text.SimilarTo(name));
            QueryOrder<Stock>.By(x => x.Id);
            repo.SearchManyAsync(x => x.Text.FullText(name)).Where(x => x.Note == name);
            """);
        Assert.IsEmpty(valid, string.Join("\n", valid));
        var invalid = await Analyze("""
            repo.QueryPageAsync(filter: x => x.Note != null, match: x => x.Name.SimilarTo(name));
            repo.QueryPageAsync(branches: [x => x.Note.FullText(name), x => x.Text == name]);
            repo.SearchFirstAsync(x => x.Name.FullText(name));
            repo.QueryPageAsync(x => x.Score > 1, order: QueryOrder<IRow>.By(x => x.Note));
            """);
        Assert.AreEqual(4, invalid.Count(d => d.Id == FilterIndexAnalyzer.SearchModeDiagnosticId), string.Join("\n", invalid));
        Assert.AreEqual(2, invalid.Count(d => d.Id == FilterIndexAnalyzer.DiagnosticId));
        Assert.AreEqual(6, invalid.Length);
    }

    [TestMethod]
    public async Task StartupWarningIsScopedToExplicitUnconfiguredPersistence()
    {
        const string source = """
            using InterfaceDB.Engine.Indexes;
            using InterfaceDB.Engine.Storage;
            using InterfaceDB.Networking.Tcp.Search;
            namespace InterfaceDB.Networking.Tcp.Search {
                public sealed record TcpSearchIndexPersistence {
                    public string DatasetVersion { get; init; }
                    public IndexStartupStrategy? SearchIndexStartup { get; init; }
                    public IIndexStartupPolicy StartupPolicy { get; init; }
                }
            }
            public class Other { public bool UsePersistentSearchIndexCatalog { get; init; } }
            public sealed class Cases {
                void Configure(bool enabled, IIndexStartupPolicy policy) {
                    _ = new StoragePolicy();
                    _ = new Other { UsePersistentSearchIndexCatalog = true };
                    _ = StoragePolicy.Default with { UsePersistentSearchIndexCatalog = false };
                    _ = new StoragePolicy { UsePersistentSearchIndexCatalog = enabled };
                    _ = StoragePolicy.Default with { UsePersistentSearchIndexCatalog = true }; // warn
                    _ = new StoragePolicy { SearchIndexStartup = null, UsePersistentSearchIndexCatalog = true }; // warn
                    _ = new StoragePolicy { SearchIndexStartup = IndexStartupStrategy.ValidateAndRepair, UsePersistentSearchIndexCatalog = true };
                    TcpSearchIndexPersistence tcp = new() { DatasetVersion = "v1" }; // warn
                    _ = tcp with { DatasetVersion = "v2" };
                    _ = new TcpSearchIndexPersistence { DatasetVersion = "v1", StartupPolicy = policy };
                    _ = new TcpSearchIndexPersistence { DatasetVersion = "v1", SearchIndexStartup = IndexStartupStrategy.ReplayChanges };
                    _ = new IndexPlacementOptions { Location = IndexLocation.LocalMemory };
                    _ = new IndexPlacementOptions { Location = IndexLocation.LocalPersistent }; // warn
                    _ = new IndexPlacementOptions { Location = IndexLocation.Remote }; // warn
                    _ = new IndexPlacementOptions { Location = IndexLocation.Synchronized }; // warn
                    _ = new IndexPlacementOptions { Location = IndexLocation.Remote, Startup = IndexStartupStrategy.Rebuild };
                }
            }
            """;
        var compilation = CSharpCompilation.Create("StartupWarnings", [CSharpSyntaxTree.ParseText(source)],
            References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.IsEmpty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var warnings = await compilation.WithAnalyzers([new IndexStartupAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        Assert.IsTrue(warnings.All(d => d.Id == IndexStartupAnalyzer.DiagnosticId && d.Severity == DiagnosticSeverity.Warning));
        var lines = source.Split('\n');
        CollectionAssert.AreEquivalent(Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains("// warn")).ToArray(),
            warnings.Select(d => d.Location.GetLineSpan().StartLinePosition.Line).ToArray());
    }

    private static readonly PortableExecutableReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    private static async Task<ImmutableArray<Diagnostic>> Analyze(string code, string attribute = "[EncryptedStorageField]")
    {
        var source = $$"""
            using System;
            using System.Linq;
            using System.Linq.Expressions;
            using InterfaceDB.Contracts;
            using InterfaceDB.Engine.Indexes;
            using InterfaceDB.Repositories;
            using InterfaceDB.Repositories.Notifications;
            using InterfaceDB.Repositories.Relationships;
            public interface IOther { [SearchIndex] string Name { get; } }
            public class Address { public string City; [NotSearchIndexed] public bool Private; }
            public static class Other { public class SearchIndexAttribute : Attribute {} }
            public interface IRow : IStoredContract<IRow> {
                [SearchIndex] string Name { get; }
                [SearchIndex] int? Score { get; }
                [SearchIndex(SearchIndexMode.FullText | SearchIndexMode.Vector)] string Text { get; }
                [SearchIndex] Address Address { get; }
                [StorageAccessClaim("tenant")] string Tenant { get; }
                [SearchIndex(SearchIndexMode.Prefix)] int BadMode { get; }
                [Other.SearchIndex] bool Fake { get; }
                [SearchIndex] byte[] Blob { get; }
                string Note { get; }
            }
            public interface IChild : IRow { [SearchIndex] int Grade { get; } }
            [SearchIndex] public interface IScoped : IStoredContract<IScoped> {
                int Id { get; }
                [NotSearchIndexed] bool Excluded { get; }
                {{attribute}} string Secret { get; }
            }
            public sealed class Stock : IScoped {
                public int Id { get; set; }
                public bool Excluded { get; set; }
                public string Secret { get; set; }
                public IObjectEnvelope<IScoped> Envelope { get; private set; }
            }
            [SearchIndex] public interface IBase {
                int Inherited { get; }
                [SearchIndex] int Explicit { get; }
            }
            [NotSearchIndexed] public interface IOptOut : IBase, IStoredContract<IOptOut> { }
            public class Different { public void QueryManyAsync(Expression<Func<IRow,bool>> test) {} }
            public class Consumer {
                static readonly Expression<Func<IRow,bool>> Test = x => x.Note == null;
                static bool Local(IRow x) => x.Note.Length != 0;
                void Check(IRepository<IRow> repo, IIndexManager<IRow> manager, InterfaceRepositoryDb<IRow> concrete,
                    IRepository<IOptOut> optOut, IRelationship<IRow,IRow,int> link, IRepository<IScoped> scoped, IRepositoryNotifications<IRow> events, string name) {
                    {{code}}
                }
            }
            """;

        var compilation = CSharpCompilation.Create("FilterChecks", [CSharpSyntaxTree.ParseText(source)],
            References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.IsEmpty(errors, string.Join("\n", errors.AsEnumerable()));
        return await compilation.WithAnalyzers([new FilterIndexAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }
}
