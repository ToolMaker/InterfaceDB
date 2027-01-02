#requires -Version 7.0
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

# Describe the actual test identifiers. A file name need not match its partial class.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $File)
$ErrorActionPreference = 'Stop'
$text = [IO.File]::ReadAllText($File)
$tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($text)
if ($tree.GetRoot().ContainsDiagnostics) { throw "Cannot parse test source $File." }
foreach ($node in $tree.GetRoot().DescendantNodes()) {
    if ($node -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax]) { continue }
    if (!($node.AttributeLists.Attributes.Name -match '(?:^|\.)(DataTestMethod|TestMethod)(Attribute)?$')) { continue }
    $namespaces = @()
    $types = @()
    foreach ($parent in $node.Ancestors()) {
        if ($parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.BaseNamespaceDeclarationSyntax]) {
            $namespaces = @($parent.Name.ToString()) + $namespaces
        } elseif ($parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax]) {
            $types = @($parent.Identifier.ValueText) + $types
        }
    }
    if (!$namespaces.Count) { throw "Place $($node.Identifier.ValueText) in a test namespace in $File." }
    $short = ($types -join '+') + '.' + $node.Identifier.ValueText
    [pscustomobject]@{
        Member = $short
        FullName = ($namespaces -join '.') + '.' + $short
    }
}
