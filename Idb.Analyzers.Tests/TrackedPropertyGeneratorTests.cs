// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace InterfaceDB.Development.Tests.Tools.Analyzers;

[TestClass]
public sealed class TrackedPropertyGeneratorTests
{
    [TestMethod]
    public void EmitsOnlyRequestedSettersAndLeavesValidationUntouched()
    {
        const string source = """
            using InterfaceDB.Contracts;
            namespace Consumers;
            public partial class Editor<T> where T : class
            {
                public sealed partial class Person
                {
                    [TrackedProperty] public partial T? Value { get; set; }
                    [TrackedProperty] public partial int Age { get; set; }
                    public string Name { get => field; set => field = value.Trim(); } = "";
                }
            }
            """;
        var result = Run(source);
        Assert.AreEqual(2, result.GeneratedTrees.Length);
        Assert.AreEqual(0, result.Diagnostics.Length);
        foreach (var tree in result.GeneratedTrees)
        {
            StringAssert.Contains(tree.ToString(), "PropertyChanging(this, nameof(");
            Assert.IsFalse(tree.ToString().Contains("Name", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void DistinctGenericAndEscapedNamesCannotDropTheOtherSetter()
    {
        const string source = """
            using InterfaceDB.Contracts;
            public partial class Person<T> { [TrackedProperty] public partial int @event { get; set; } }
            public partial class Person_T_ { [TrackedProperty] public partial int @event { get; set; } }
            """;
        var result = Run(source);
        Assert.AreEqual(2, result.GeneratedTrees.Length);
        Assert.IsEmpty(result.Diagnostics);
    }

    [TestMethod]
    public void AnExistingOverrideIsPreservedAndHasAnActionableWarning()
    {
        const string source = """
            using InterfaceDB.Contracts;
            public class Model { public virtual int Quantity { get; set; } }
            public partial class Person : Model
            {
                [TrackedProperty] public override int Quantity { get => base.Quantity; set => base.Quantity = value > 0 ? value : 0; }
            }
            """;
        var result = Run(source);
        Assert.AreEqual(0, result.GeneratedTrees.Length);
        var warning = result.Diagnostics.Single();
        Assert.AreEqual("IDB010", warning.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, warning.Severity);
        StringAssert.Contains(warning.GetMessage(), "Quantity");
    }

    [TestMethod]
    public void TrackedObject_OneSlotSupportsMultipleContractsAndEscapedNestedGenericNames()
    {
        const string source = """
            using InterfaceDB.Contracts;
            namespace Consumer;
            public interface IFirst : IStoredContract<IFirst> { }
            public interface ISecond : IFirst, IStoredContract<ISecond> { }
            [System.AttributeUsage(System.AttributeTargets.GenericParameter)]
            public sealed class InputAttribute : System.Attribute { }
            public partial class Container<[Input] T> where T : class
            {
                [TrackedObject]
                public sealed partial class @class : ISecond
                {
                    IObjectEnvelope<IFirst>? IStoredContract<IFirst>.Envelope => null;
                    IObjectEnvelope<ISecond>? IStoredContract<ISecond>.Envelope => null;
                    public int __interfaceDbChangeState { get; set; }
                    [TrackedProperty] public partial int Count { get; set; }
                }
            }
            """;
        var result = Run(source);
        Assert.IsEmpty(result.Diagnostics);
        Assert.AreEqual(2, result.GeneratedTrees.Length);
        var state = result.GeneratedTrees.Single(s => s.ToString().Contains("IGeneratedChangeTracking")).ToString();
        StringAssert.Contains(state, "Slot __interfaceDbChangeState_;");
        StringAssert.Contains(state, "System.NonSerialized");
        StringAssert.Contains(state, "request.Apply(ref __interfaceDbChangeState_)");
    }

    [TestMethod]
    [DataRow("public sealed record Person")]
    [DataRow("[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] public sealed partial class Person")]
    [DataRow("public partial class Person")]
    [DataRow("public sealed class Person")]
    [DataRow("public sealed partial class Person : Parent, IModel")]
    public void TrackedObject_UnsupportedShapesStayOnStandardTracking(string declaration)
    {
        var source = "using InterfaceDB.Contracts; public class Parent {} public interface IModel : IStoredContract<IModel> {} " +
            "[TrackedObject] " + declaration + (declaration.Contains(':') ? "" : " : IModel") +
            " { public IObjectEnvelope<IModel>? Envelope { get; private set; } }";
        var result = Run(source);
        Assert.IsEmpty(result.GeneratedTrees);
        Assert.AreEqual("IDB012", result.Diagnostics.Single().Id);
    }

    private static GeneratorDriverRunResult Run(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14);
        var compilation = CSharpCompilation.Create("TrackingChecks", [CSharpSyntaxTree.ParseText(source, options)],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new TrackedPropertyGenerator().AsSourceGenerator()], parseOptions: options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var compiled, out _);
        var errors = compiled.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
        return driver.GetRunResult();
    }
}
