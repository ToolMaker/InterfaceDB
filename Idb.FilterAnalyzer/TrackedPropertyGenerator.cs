// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace InterfaceDB.Tools.Analyzers;

[Generator(LanguageNames.CSharp)]
public sealed class TrackedPropertyGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor Handwritten = new(
        "IDB010", "A tracked property needs an unimplemented partial declaration",
        "InterfaceDB left '{0}' untouched. Remove [TrackedProperty] to keep the custom implementation, or declare a partial get/set property in a partial class.",
        "InterfaceDB.Tracking", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedModel = new(
        "IDB012", "Object-local tracking needs a sealed partial stored class",
        "InterfaceDB left '{0}' on standard tracking. Use [TrackedObject] on a sealed partial stored class without a custom base, layout, cloning or finalization, inside partial classes.",
        "InterfaceDB.Tracking", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.ForAttributeWithMetadataName(
            "InterfaceDB.Contracts.TrackedObjectAttribute",
            static (node, _) => node is TypeDeclarationSyntax,
            static (attribute, _) => attribute);
        context.RegisterSourceOutput(models, static (output, model) => EmitBinding(output, model));

        var properties = context.SyntaxProvider.ForAttributeWithMetadataName(
            "InterfaceDB.Contracts.TrackedPropertyAttribute",
            static (node, _) => node is PropertyDeclarationSyntax,
            static (attribute, _) => ((IPropertySymbol)attribute.TargetSymbol, (PropertyDeclarationSyntax)attribute.TargetNode));
        context.RegisterSourceOutput(properties, static (output, property) =>
            Emit(output, property.Item1, property.Item2));
    }

    private static void Emit(SourceProductionContext output, IPropertySymbol property, PropertyDeclarationSyntax syntax)
    {
        var containers = syntax.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().ToArray();
        if (!property.IsPartialDefinition || property.PartialImplementationPart is not null ||
            property.IsStatic || property.GetMethod is null || property.SetMethod is not { IsInitOnly: false } ||
            property.ExplicitInterfaceImplementations.Length != 0 || property.Name == "Envelope" ||
            containers.Length == 0 || containers.Any(c => c is not ClassDeclarationSyntax ||
                !c.Modifiers.Any(SyntaxKind.PartialKeyword) || c.Modifiers.Any(SyntaxKind.FileKeyword)))
        {
            output.ReportDiagnostic(Diagnostic.Create(Handwritten, syntax.Identifier.GetLocation(), property.Name));
            return;
        }

        // C# 14's implicit field keeps the serialized layout of an auto-property.
        // A developer-owned setter is never rewritten or shadowed.
        var source = BeginClass(property, containers);
        foreach (var modifier in syntax.Modifiers) source.Append(modifier.Text).Append(' ');
        source.Append(property.Type.ToDisplayString(TypeFormat)).Append(' ').Append(syntax.Identifier.Text).AppendLine(" {");
        foreach (var accessor in syntax.AccessorList!.Accessors)
        {
            source.AppendLine("[global::System.Runtime.CompilerServices.CompilerGenerated]");
            if (accessor.IsKind(SyntaxKind.SetAccessorDeclaration))
                source.AppendLine("[global::InterfaceDB.Contracts.GeneratedChangeSetter]");
            foreach (var modifier in accessor.Modifiers) source.Append(modifier.Text).Append(' ');
            if (accessor.IsKind(SyntaxKind.GetAccessorDeclaration)) source.AppendLine("get => field;");
            else source.Append("set { global::InterfaceDB.Contracts.StoredContractChangeTracking.PropertyChanging(this, nameof(")
                .Append(syntax.Identifier.Text).AppendLine(")); field = value; }");
        }
        source.AppendLine("}");
        foreach (var _ in containers) source.AppendLine("}");

        var key = property.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + property.Name;
        AddSource(output, source, key, ".Tracked.g.cs");
    }

    private static void EmitBinding(SourceProductionContext output, GeneratorAttributeSyntaxContext model)
    {
        var type = (INamedTypeSymbol)model.TargetSymbol;
        var syntax = (TypeDeclarationSyntax)model.TargetNode;
        var containers = syntax.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().ToArray();
        var compilation = model.SemanticModel.Compilation;
        var contract = compilation.GetTypeByMetadataName("InterfaceDB.Contracts.IStoredContract`1");
        var host = compilation.GetTypeByMetadataName("InterfaceDB.Contracts.IGeneratedChangeTracking");
        var cloneable = compilation.GetTypeByMetadataName("System.ICloneable");
        if (type.IsRecord || type.IsStatic || !type.IsSealed || type.BaseType?.SpecialType != SpecialType.System_Object ||
            !type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, contract)) ||
            type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, host) ||
                SymbolEqualityComparer.Default.Equals(i, cloneable)) ||
            type.GetMembers().OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Destructor) ||
            type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute") ||
            containers.Any(c => c is not ClassDeclarationSyntax ||
                !c.Modifiers.Any(SyntaxKind.PartialKeyword) || c.Modifiers.Any(SyntaxKind.FileKeyword)))
        {
            output.ReportDiagnostic(Diagnostic.Create(UnsupportedModel, syntax.Identifier.GetLocation(), type.Name));
            return;
        }

        var source = BeginClass(type, containers, "global::InterfaceDB.Contracts.IGeneratedChangeTracking");
        // A model can use only the abstractions package. Do not introduce serializer dependencies.
        source.AppendLine("[global::System.NonSerialized, global::System.Runtime.CompilerServices.CompilerGenerated]");
        IgnoreIfPresent("System.Runtime.Serialization.IgnoreDataMemberAttribute");
        IgnoreIfPresent("System.Text.Json.Serialization.JsonIgnoreAttribute");
        IgnoreIfPresent("MessagePack.IgnoreMemberAttribute");
        IgnoreIfPresent("ProtoBuf.ProtoIgnoreAttribute");

        var name = "__interfaceDbChangeState";
        while (!type.GetMembers(name).IsEmpty || type.TypeParameters.Any(p => p.Name == name)) name += "_";
        source.Append("private global::InterfaceDB.Contracts.ChangeTrackingAccess.Slot ").Append(name).AppendLine(";");
        source.AppendLine("void global::InterfaceDB.Contracts.IGeneratedChangeTracking.AccessChangeTracking(");
        source.Append("    ref global::InterfaceDB.Contracts.ChangeTrackingAccess request) => request.Apply(ref ")
            .Append(name).AppendLine(");");
        foreach (var _ in containers) source.AppendLine("}");
        AddSource(output, source, type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), ".TrackedObject.g.cs");

        void IgnoreIfPresent(string attribute)
        {
            if (compilation.GetTypeByMetadataName(attribute) is { DeclaredAccessibility: Accessibility.Public })
                source.Append("[global::").Append(attribute).AppendLine("]");
        }
    }

    private static StringBuilder BeginClass(ISymbol symbol, TypeDeclarationSyntax[] containers, string? capability = null)
    {
        var source = new StringBuilder("// <auto-generated/>\n#nullable enable\n");
        if (!symbol.ContainingNamespace.IsGlobalNamespace)
            source.Append("namespace ").Append(symbol.ContainingNamespace.ToDisplayString()).AppendLine(";");
        foreach (var type in containers)
        {
            source.Append("partial class ").Append(type.Identifier.Text);
            // Attributes on generic parameters belong to the original declaration.
            if (type.TypeParameterList is { } parameters)
                source.Append('<').Append(string.Join(", ", parameters.Parameters.Select(p => p.Identifier.Text))).Append('>');
            if (capability is not null && type == containers[containers.Length - 1])
                source.Append(" : ").Append(capability);
            source.AppendLine(" {");
        }
        return source;
    }

    private static void AddSource(SourceProductionContext output, StringBuilder source, string key, string suffix)
    {
        // Keep generic arguments distinct from legal identifiers such as Person_T_.
        var name = new StringBuilder();
        foreach (var c in key)
        {
            if (char.IsLetterOrDigit(c) || c == '.') name.Append(c);
            else name.Append('_').Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
        }
        output.AddSource(name.Append(suffix).ToString(), SourceText.From(source.ToString(), Encoding.UTF8));
    }
}
