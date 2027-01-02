// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Tools.Analyzers;

[TestClass]
public sealed class EngineDesignAnalyzerTests
{
    [TestMethod]
    public async Task ProductionSourceUsesSharedCapabilities()
    {
        var root = FindRoot();
        string[] directories = ["src", "Idb.Libraries", "InterfaceDB.Storage.SegmentCore",
            "InterfaceDB.Transport", "InterfaceDB.Authentication", "Idb.Analyzers", "Idb.FilterAnalyzer"];
        var sources = directories.SelectMany(folder => Sources(Path.Combine(root, folder)))
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file),
                path: Path.GetRelativePath(root, file).Replace('\\', '/')));
        var diagnostics = await Analyze(sources);
        var actual = diagnostics.Select(diagnostic =>
        {
            var location = diagnostic.Location;
            var tree = location.SourceTree!;
            return $"{diagnostic.Id} {tree.FilePath} {tree.GetText().ToString(location.SourceSpan)}";
        }).ToArray();
        CollectionAssert.AreEquivalent(EngineDesignBaseline.Entries, actual, string.Join(Environment.NewLine, actual));

        var legacy = File.ReadAllText(Path.Combine(root, "InterfaceDB.Storage.SegmentCore", "ObjectLog",
            "ObjectLogContracts.cs"));
        var contract = CSharpSyntaxTree.ParseText(legacy).GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InterfaceDeclarationSyntax>()
            .Single(i => i.Identifier.ValueText == "IDurableFileSystem");
        Assert.IsTrue(contract.BaseList?.Types.Any(t =>
            t.Type.ToString().EndsWith("Files.Contracts.IDurableFileSystem", StringComparison.Ordinal)) == true);
    }

    [TestMethod]
    public async Task DetectsDirectChecksAndFlushesButPermitsConstructionAndDifferentArity()
    {
        var diagnostics = await Analyze([CSharpSyntaxTree.ParseText("""
            interface IPoint { }
            interface IPoint<T> { }
            namespace Another { interface IPoint { } }
            class Store
            {
                void Check(dynamic output, object encryptor)
                {
                    output.Flush(flushToDisk: (true));
                    output?.Flush(true);
                    RandomAccess.FlushToDisk(output);
                    output.Flush(false);
                    _ = encryptor is EncryptionNone;
                    _ = encryptor is not Security.EncryptionNone;
                    _ = encryptor as EncryptionNone;
                    _ = encryptor.GetType() == typeof(EncryptionNone);
                    _ = new EncryptionNone();
                }
            }
            """)]);
        CollectionAssert.AreEquivalent(new[] { "IDBD001", "IDBD001", "IDBD001",
            "IDBD002", "IDBD002", "IDBD002", "IDBD002", "IDBD003", "IDBD003" },
            diagnostics.Select(d => d.Id).ToArray());
    }

    private static Task<ImmutableArray<Diagnostic>> Analyze(IEnumerable<SyntaxTree> trees)
        => CSharpCompilation.Create("EngineSource", trees)
            .WithAnalyzers([new EngineDesignAnalyzer()]).GetAnalyzerDiagnosticsAsync();

    private static IEnumerable<string> Sources(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
            if (!file.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)) yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (Path.GetFileName(child) is "bin" or "obj" or "artifacts" ||
                File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var file in Sources(child)) yield return file;
        }
    }

    private static string FindRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(source), AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var dir = start is null ? null : new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Idb.Libraries", "Idb.Libraries.csproj")))
                    return dir.FullName;
        throw new DirectoryNotFoundException("The engine design checks require the InterfaceDB source checkout.");
    }
}
