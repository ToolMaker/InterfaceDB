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

    private static readonly PortableExecutableReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    private static async Task<ImmutableArray<Diagnostic>> Analyze(string code)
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
                [EncryptedStorageField] string Secret { get; }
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
