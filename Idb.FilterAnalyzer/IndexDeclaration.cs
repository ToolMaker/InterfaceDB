// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.CodeAnalysis;

namespace InterfaceDB.Tools.Analyzers;

// Mirror SearchIndexDiscovery on compiler symbols. Runtime validation uses the
// discovered getter chain, so disabling this diagnostic cannot relax the rule.
internal static class IndexDeclaration
{
    internal enum Kind { Missing, Container, Indexed }

    internal static Kind Classify(INamedTypeSymbol scope, ISymbol member, bool nested)
    {
        var type = member switch
        {
            IFieldSymbol { DeclaredAccessibility: Accessibility.Public } field => field.Type,
            IPropertySymbol { IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public } property => property.Type,
            _ => null
        };
        if (type is null || member.IsStatic || Has(member, "NotSearchIndexedAttribute")
            || !AllowsSearch(member)) return Kind.Missing;

        var claim = Has(member, "StorageAccessClaimAttribute");
        if (!DeclaredBy(scope, member)) return Kind.Missing;
        var index = Find(member, "SearchIndexAttribute");
        var scopeExcluded = Has(scope, "NotSearchIndexedAttribute");
        var implicitIndex = !scopeExcluded && (nested || Has(scope, "SearchIndexAttribute"));
        if (!scopeExcluded && scope.TypeKind == TypeKind.Interface && !SymbolEqualityComparer.Default.Equals(scope, member.ContainingType))
            implicitIndex = !Has(member.ContainingType, "NotSearchIndexedAttribute")
                && (implicitIndex || Has(member.ContainingType, "SearchIndexAttribute"));
        if (index is null && !implicitIndex && !claim) return Kind.Missing;

        var actual = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0] : type;
        if (IsScalar(actual))
        {
            if (index is null || index.ConstructorArguments.Length == 0)
                return Kind.Indexed;
            // Discovery strips prefix, suffix and contains modes on non-strings.
            var mode = Convert.ToInt32(index.ConstructorArguments[0].Value);
            if (actual.SpecialType == SpecialType.System_String)
                return mode == 0 || (mode & 31) != 0 || claim ? Kind.Indexed : Kind.Missing;
            return mode == 0 || (mode & 3) != 0 ? Kind.Indexed : Kind.Missing;
        }

        // Only a member-level declaration opts a complex object into recursion.
        return index is not null && actual.SpecialType != SpecialType.System_Object
            && actual is INamedTypeSymbol named
            && named.SpecialType != SpecialType.System_Collections_IEnumerable
            && !named.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable)
            ? Kind.Container : Kind.Missing;
    }

    internal static Kind ContractIndex(INamedTypeSymbol row, ISymbol member, INamedTypeSymbol contract)
    {
        if (member is not IPropertySymbol || Has(member, "NotSearchIndexedAttribute")
            || !AllowsSearch(member)) return Kind.Missing;
        foreach (var source in contract.AllInterfaces.Prepend(contract)
            .SelectMany(type => type.GetMembers(member.Name)).OfType<IPropertySymbol>())
        {
            if (SymbolEqualityComparer.Default.Equals(source, member)
                || SymbolEqualityComparer.Default.Equals(row.FindImplementationForInterfaceMember(source), member))
                return Classify(contract, source, false);
        }
        return Kind.Missing;
    }

    internal static bool SupportsContractMode(INamedTypeSymbol row, IPropertySymbol member,
        INamedTypeSymbol contract, string operation)
        => !Has(member, "NotSearchIndexedAttribute") && AllowsSearch(member) &&
           contract.AllInterfaces.Prepend(contract).SelectMany(c => c.GetMembers(member.Name)).OfType<IPropertySymbol>()
               .Any(source => SymbolEqualityComparer.Default.Equals(row.FindImplementationForInterfaceMember(source), member)
                   && SupportsMode(contract, source, operation));

    internal static bool SupportsMode(INamedTypeSymbol contract, IPropertySymbol member, string operation)
    {
        var attribute = Find(member, "SearchIndexAttribute");
        var flags = attribute is { ConstructorArguments.Length: > 0 }
            ? Convert.ToInt32(attribute.ConstructorArguments[0].Value) : 0;
        if (operation == "Exact")
            return Classify(contract, member, false) == Kind.Indexed
                && (flags == 0 || (flags & 1) != 0 || Has(member, "StorageAccessClaimAttribute"));
        return contract.TypeKind == TypeKind.Interface && DeclaredBy(contract, member)
            && member.Type.SpecialType == SpecialType.System_String && !member.IsIndexer
            && member.GetMethod?.DeclaredAccessibility == Accessibility.Public
            && !Has(member, "NotSearchIndexedAttribute") && AllowsSearch(member)
            && (flags & (operation == "FullText" ? 32 : 64)) != 0;
    }

    internal static bool ExplicitProtectedIndex(ISymbol member)
        => Has(member, "EncryptedStorageFieldAttribute") && Has(member, "SearchIndexAttribute")
            && !Has(member, "NotSearchIndexedAttribute");

    private static bool AllowsSearch(ISymbol member)
        => Find(member, "EncryptedStorageFieldAttribute") is not { } encrypted
            || (ExplicitProtectedIndex(member) && member.ContainingType.TypeKind == TypeKind.Interface
                && !Has(member, "StorageAccessClaimAttribute") &&
                encrypted.NamedArguments.Any(pair => pair.Key == "AllowSearchIndex" && pair.Value.Value is true));

    private static bool IsScalar(ITypeSymbol type)
        => type.TypeKind == TypeKind.Enum || type.SpecialType is
            SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte or
            SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64 or
            SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64 or
            SpecialType.System_Decimal or SpecialType.System_Single or SpecialType.System_Double or
            SpecialType.System_Char or SpecialType.System_String or SpecialType.System_DateTime
            || type.Name is "Guid" or "TimeSpan" or "DateTimeOffset" && type.ContainingNamespace.ToDisplayString() == "System";

    private static bool DeclaredBy(INamedTypeSymbol scope, ISymbol member)
    {
        if (scope.TypeKind == TypeKind.Interface && !SymbolEqualityComparer.Default.Equals(scope, member.ContainingType))
        {
            var declarations = scope.AllInterfaces.Prepend(scope)
                .SelectMany(type => type.GetMembers(member.Name)).OfType<IPropertySymbol>()
                .Where(p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public).Take(2).ToArray();
            return declarations.Length == 1 && SymbolEqualityComparer.Default.Equals(declarations[0], member);
        }
        for (INamedTypeSymbol? current = scope; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, member.ContainingType)) return true;
            if (current.GetMembers(member.Name).Any(m => m.Kind == member.Kind)) return false;
        }
        return false;
    }

    private static bool Has(ISymbol symbol, string attribute) => Find(symbol, attribute) is not null;

    private static AttributeData? Find(ISymbol? symbol, string attribute)
    {
        while (symbol is not null)
        {
            foreach (var value in symbol.GetAttributes())
                if (value.AttributeClass is { } type && type.MetadataName == attribute
                    && type.ContainingType is null && type.ContainingNamespace.ToDisplayString() == "InterfaceDB.Contracts")
                    return value;
            symbol = symbol switch
            {
                INamedTypeSymbol type => type.BaseType,
                IPropertySymbol property => property.OverriddenProperty,
                _ => null
            };
        }
        return null;
    }
}
