// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Tools.Designer;
using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Editing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace InterfaceDB.Development.Tests.Tools.Designer;

[TestClass]
public sealed class DesignerDraftTests
{
    private readonly IDraftLanguage _language = new CSharpDraftLanguage();

    [TestMethod]
    public void Draft_ProducesACompilableStoredContractWithStructuredEdits()
    {
        var code = _language.New(null);
        code = _language.Header(code, "IOrder", "Sample.Contracts", "2.0.1");
        code = _language.SetField(code, -1, new("Name", "string?", "Exact | Prefix", false));
        code = _language.SetField(code, -1, new("User", "Guid", "Inherit", false, "Sample.Contracts.IUser", "Id"));
        code = _language.SetField(code, -1, new("Label", "string", "Exclude", true));
        var info = _language.Inspect(code);
        Assert.IsEmpty(info.Errors);
        Assert.AreEqual("2.0.1", info.Version);
        Assert.AreEqual("IOrder.cs", info.FileName);
        Assert.AreEqual("Sample.Contracts", info.Namespace);
        Assert.AreEqual("Exact | Prefix", info.Fields[1].Search);
        Assert.AreEqual("Sample.Contracts.IUser", info.Fields[2].Target);
        Assert.AreEqual("Id", info.Fields[2].TargetKey);
        Assert.IsTrue(info.Fields[3].Encrypted);
        Assert.Contains("IStoredContract<IOrder>", code);
        Assert.DoesNotContain("IRecord", code);
        Assert.Contains("NotSearchIndexed", code);
        AssertCompiles(code + "\npublic interface IUser { Guid Id { get; } }");

        var moved = _language.MoveOrDelete(code, 3, 2);
        Assert.AreEqual("Label", _language.Inspect(moved).Fields[2].Name);
        var removed = _language.MoveOrDelete(moved, 1, null);
        var changed = _language.SetField(removed, 2, new("Owner", "Guid?", "Exact", false));
        Assert.AreEqual("Owner", _language.Inspect(changed).Fields[2].Name);
        Assert.DoesNotContain("StorageRelationship", changed);
        AssertCompiles(changed);
    }

    [TestMethod]
    public void Draft_PreservesCompressionAndExplicitProtectedSearchChoices()
    {
        var code = _language.New(null);
        var body = new DraftField("Body", "string?", "Exact | FullText | Vector", true)
            { Compressed = true, AllowSearchIndex = true, CacheDecryptedString = true };
        code = _language.SetField(code, -1, body);
        AssertCompiles(code);
        var info = _language.Inspect(code);
        Assert.IsEmpty(info.Errors);
        Assert.AreEqual(body, info.Fields.Last());
        var withProfile = code.Replace("EncryptedStorageField(", "EncryptedStorageField(\"books\", ", StringComparison.Ordinal);
        code = _language.SetField(withProfile, 1, body with { CacheDecryptedString = false, Name = "Story" });
        Assert.Contains("\"books\"", code);
        Assert.DoesNotContain("CacheDecryptedString", code);
        Assert.Contains("AllowSearchIndex", code);
        AssertCompiles(code);
        var disabled = _language.SetField(code, 1, body with { AllowSearchIndex = false, Search = "Exclude" });
        Assert.DoesNotContain("AllowSearchIndex", disabled);
        Assert.Contains("CompressedStorageField", disabled);
        Assert.Contains("\"books\"", disabled);
        AssertCompiles(disabled);
        Assert.IsNotEmpty(_language.Inspect(_language.SetField(code, 1, body with { Type = "int" })).Errors);
        Assert.IsNotEmpty(_language.Inspect(_language.SetField(code, 1, body with { AllowSearchIndex = false })).Errors);
        Assert.IsNotEmpty(_language.Inspect(_language.SetField(code, 1, new("Count", "int", "Vector", false))).Errors);
    }

    [TestMethod]
    public void Draft_RenameUpdatesOnlyReferencesBoundToTheInterface()
    {
        const string before = """
            namespace Shop;
            /// <summary>ITree is a contract.</summary>
            public interface ITree
            {
                ITree? Parent { get; }
                Other.ITree External { get; }
                ITree Move(ITree other);
                string Kind => "ITree";
            }
            """;
        var changed = _language.Header(before, "IBranch", "Shop", "");
        Assert.Contains("IBranch? Parent", changed);
        Assert.Contains("Other.ITree External", changed);
        Assert.Contains("IBranch Move(IBranch other)", changed);
        Assert.Contains("ITree is a contract.", changed);
        Assert.Contains("\"ITree\"", changed);
        Assert.DoesNotContain("using InterfaceDB.", changed);
        AssertCompiles(changed);
        var plain = _language.SetField(changed, -1, new("@event", "List<Guid>", "Inherit", false));
        Assert.DoesNotContain("using InterfaceDB.", plain);
        AssertCompiles(plain);
        AssertCompiles(_language.Header(plain, "@class", "Shop", ""));
        var withIndex = _language.SetField(changed, -1, new("Id", "Guid", "Exact", false));
        Assert.Contains("using InterfaceDB.Contracts;", withIndex);
        AssertCompiles(withIndex);
    }

    [TestMethod]
    public void Draft_PreservesImportsForPublishedPackages()
    {
        var previous = "using Idb.Libraries.Abstractions.Dtos;\nnamespace Shop;\npublic interface IOrder : IStoredContract<IOrder> { }";
        var edited = _language.SetField(previous, -1, new("Id", "Guid", "Exact", false));
        Assert.Contains("using Idb.Libraries.Abstractions.Attributes;", edited);
        Assert.DoesNotContain("using InterfaceDB.Contracts;", edited);
    }

    [TestMethod]
    public void Draft_StoragePoliciesRoundTripWhileKeepingUnrelatedMarkers()
    {
        var code = _language.New("Shop");
        var desired = new DraftStorage("Include", "Membership", "Group", true, "Orders");
        code = _language.Header(code, "IOrder", "Shop", "1.0.0", desired);
        Assert.AreEqual(desired, _language.Inspect(code).Storage);
        AssertCompiles(code);
        code = _language.Header(code, "IOrder", "Shop", "1.1.0", new("Exclude", "User"));
        Assert.Contains("[NotSearchIndexed]", code);
        Assert.Contains("StorageAccessMode.User", code);
        Assert.DoesNotContain("EncryptedStorage", code);
        Assert.DoesNotContain("Membership", code);
        AssertCompiles(code);
        code = _language.Header(code, "IOrder", "Shop", "1.2.0", new());
        Assert.AreEqual(new DraftStorage(), _language.Inspect(code).Storage);
        Assert.Contains("SearchIndexMode.Exact", code);
        Assert.Contains("StorageScope", code);
        AssertCompiles(code);
        Assert.Throws<ArgumentException>(() => _language.Header(code, "IOrder", "Shop", "", new("Include", "Membership")));
    }

    [TestMethod]
    public async Task Draft_RetainsUnrelatedAttributesPartialMembersAndOriginalSource()
    {
        using var tree = new DesignerFiles();
        const string original = """
            using System;
            namespace Demo;
            /// <summary>Contract documentation</summary>
            [StorageScope(VersionTag = "1.0.0"), SearchIndex]
            public partial interface IProfile : IStoredContract<IProfile>
            {
                /// <summary>User facing name</summary>
                [Obsolete, SearchIndex(SearchIndexMode.Prefix)] string Name { get; init; }
                void Validate();
            }
            """;
        var file = tree.Write("IProfile.cs", original);
        tree.Write("Part.cs", "namespace Demo; public partial interface IProfile { int Age {get;} }");
        var source = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(tree.Root);
        var code = _language.From(source.Interfaces.Single());
        var index = Array.FindIndex(_language.Inspect(code).Fields, f => f.Name == "Name");
        code = _language.SetField(code, index, new("DisplayName", "string?", "Exclude", false));
        code = _language.Header(code, "IUser", "Demo", "2.0.0");
        Assert.AreEqual(2, _language.Inspect(code).Fields.Length);
        Assert.Contains("Obsolete", code);
        Assert.Contains("Contract documentation", code);
        Assert.Contains("User facing name", code);
        Assert.Contains("void Validate()", code);
        Assert.Contains("init;", code);
        Assert.Contains("NotSearchIndexed", code);
        Assert.DoesNotContain("SearchIndexMode.Prefix", code);
        AssertCompiles(code);
        Assert.AreEqual(original, File.ReadAllText(file));
    }

    [TestMethod]
    public async Task Draft_SavesOnlyExplicitNewFilesAndRejectsConflicts()
    {
        using var tree = new DesignerFiles();
        var writer = new DraftWriter(_language);
        var code = _language.New("Sample");
        var path = await writer.SaveNewAsync(tree.Root, code);
        Assert.AreEqual(Path.Combine(tree.Root, "IRecord.cs"), path);
        var edit = _language.SetField(code, -1, new("Price", "decimal", "Range", false));
        await Assert.ThrowsAsync<IOException>(() => writer.SaveNewAsync(tree.Root, edit));
        Assert.AreEqual(code, File.ReadAllText(path));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.SaveNewAsync(tree.Root, "interface IError {"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => writer.SaveNewAsync(tree.Root, edit, new(true)));
        Assert.AreEqual(1, Directory.GetFiles(tree.Root).Length);
    }

    [TestMethod]
    public void Draft_ReportsSyntaxNameIndexAndEncryptionProblemsBeforeWriting()
    {
        var code = _language.New(null);
        Assert.Throws<ArgumentException>(() => _language.Header(code, "my type", "Demo", ""));
        Assert.Throws<ArgumentException>(() => _language.SetField(code, -1, new("Label", "void", "Default", false)));
        Assert.Throws<ArgumentException>(() => _language.SetField(code, -1, new("class", "string", "Default", false)));
        Assert.Throws<ArgumentException>(() => _language.SetField(code, -1, new("@", "string", "Default", false)));
        Assert.Throws<ArgumentException>(() => _language.SetField(code, -1, new("Label", "int; int", "Default", false)));
        Assert.IsNotEmpty(_language.Inspect(_language.SetField(code, -1, new("Id", "string", "Default", false))).Errors);
        Assert.IsNotEmpty(_language.Inspect(_language.SetField(code, -1, new("Label", "int", "Prefix", false))).Errors);
        Assert.IsNotEmpty(_language.Inspect(_language.SetField(code, -1, new("Label", "string", "Exact", true))).Errors);
        Assert.IsNotEmpty(_language.Inspect("interface IFirst { } interface ISecond { }").Errors);
        Assert.IsNotEmpty(_language.Inspect("namespace A { partial interface IFirst {} } namespace B { partial interface IFirst {} }").Errors);
        Assert.IsNotEmpty(_language.Inspect("interface IFirst { ").Errors);
        Assert.IsNotEmpty(_language.Inspect("class Thing {}").Errors);
        Assert.IsNotEmpty(_language.Inspect("interface ITest { [StorageAccessClaim(\"name\")] int Id { get; } }").Errors);
        Assert.IsNotEmpty(_language.Inspect("interface ITest { [SearchIndex, NotSearchIndexed] string Name { get; } }").Errors);
    }

    [TestMethod]
    public async Task Compare_ShowsInterfaceLevelAndPropertyChanges()
    {
        using var tree = new DesignerFiles();
        tree.Write("Before.cs", """
            namespace Previous;
            [StorageScope(VersionTag = "1.0.0")] interface IOrder
            { Guid Id { get; } int Number { get; } string Old { get; } void Validate(); }
            """);
        tree.Write("After.cs", """
            namespace Current;
            [StorageScope(VersionTag = "2.0.0"), StorageAccess(StorageAccessMode.User)] interface IOrder
            { Guid Id { get; } long Number { get; } string Note { get; } }
            """);
        var scan = await new CSharpSourceScanner(new SourceDiscovery()).ScanAsync(tree.Root);
        var left = scan.Interfaces.Single(i => i.Namespace == "Previous");
        var right = scan.Interfaces.Single(i => i.Namespace == "Current");
        var changes = FieldChange.Compare(left, right);
        Assert.AreEqual("Same", changes.Single(c => c.Name == "Id").Kind);
        Assert.AreEqual("Removed", changes.Single(c => c.Name == "Old").Kind);
        Assert.AreEqual("Changed", changes.Single(c => c.Name == "Number").Kind);
        Assert.AreEqual("Added", changes.Single(c => c.Name == "Note").Kind);
        var details = DeclarationChange.Compare(left, right);
        Assert.AreEqual(2, details.Length);
        Assert.Contains("StorageAccess(StorageAccessMode.User)", details.Single(d => d.Name == "Attributes").Right);
        Assert.Contains("void Validate()", details.Single(d => d.Name == "Other members").Left);
    }

    // Compile only the generated fixture against the same contract assemblies as the app.
    private static void AssertCompiles(string source)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(s => Path.GetFileName(s) is "System.Private.CoreLib.dll" or "System.Runtime.dll" or "System.Collections.dll")
            .Append(typeof(StorageScopeAttribute).Assembly.Location).Append(typeof(IStoredContract<>).Assembly.Location)
            .Distinct();
        var compilation = CSharpCompilation.Create("Fixture",
            [CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText("namespace Other; public interface ITree { }")],
            paths.Select(p => MetadataReference.CreateFromFile(p)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join("\n", errors.Select(d => d.ToString())));
    }
}
