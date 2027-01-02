# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

param([string] $RepositoryRoot = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($RepositoryRoot)
$prefix = $root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
# Check the block-style workflows in this tree before running any builds.
# A release tag in a comment is a human-readable label, never the reference.
$workflows = Join-Path $root '.github/workflows'
if (Test-Path -LiteralPath $workflows -PathType Container) {
    foreach ($workflow in (Get-ChildItem -LiteralPath $workflows -File | Where-Object Extension -in '.yml', '.yaml')) {
        foreach ($line in (Get-Content -LiteralPath $workflow.FullName)) {
            if ($line -match '^\s*(?:-\s*)?[''"]?uses[''"]?\s*:\s*(.*)$') {
                $action = ($Matches[1] -replace '\s+#.*$', '').Trim().Trim('"', "'")
                if (!$action.StartsWith('./') -and $action -cnotmatch '^[\w.-]+/[\w./-]+@[a-fA-F0-9]{40}$') {
                    throw "External action must use a full commit SHA in $($workflow.Name)."
                }
            }
        }
    }
}
# Use the same project inventory as Test-Selection. Local ignored copies of
# retired projects are outside the public tree. Include new untracked projects.
if (Test-Path -LiteralPath (Join-Path $root '.git')) {
    $paths = & git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard -- '*.csproj'
    if ($LASTEXITCODE) { throw 'Cannot enumerate the source projects.' }
    $projects = @(foreach ($path in $paths) {
        $file = Join-Path $root $path
        if (Test-Path -LiteralPath $file -PathType Leaf) { Get-Item -LiteralPath $file }
    })
} else {
    $projects = Get-ChildItem -LiteralPath $root -Filter '*.csproj' -Recurse -File |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj|artifacts|\.tmp|\.codex-local)[\\/]' }
}
if (!$projects) { throw 'No source projects found.' }
foreach ($project in $projects) {
    [xml] $xml = Get-Content -LiteralPath $project.FullName
    $references = @($xml.SelectNodes('//ProjectReference') | ForEach-Object { $_.Include })
    if ($references | Where-Object { $_.Contains('$(') }) {
        $evaluated = & dotnet msbuild $project.FullName -nologo -getItem:ProjectReference
        if ($LASTEXITCODE -ne 0) { throw "Cannot evaluate project references: $($project.Name)" }
        $references = @(($evaluated | ConvertFrom-Json).Items.ProjectReference | ForEach-Object { $_.FullPath })
    }
    foreach ($reference in $references) {
        $resolved = [IO.Path]::GetFullPath([IO.Path]::Combine($project.DirectoryName, $reference.Replace('\', '/')))
        if (!$resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Public project references source outside this repository: $($project.Name) -> $reference"
        }
        if (!(Test-Path -LiteralPath $resolved -PathType Leaf)) { throw "Missing public project reference: $resolved" }
    }
    foreach ($reference in $xml.SelectNodes('//PackageReference | //Reference')) {
        $name = ([string]$reference.Include -split ',', 2)[0].Trim()
        if ($name -match '^MessagePack(?:\.|$)' -and
            $project.Name -ne 'InterfaceDB.Serialization.MessagePack.csproj') {
            throw "Only the MessagePack serializer can reference $($reference.Include) directly. Check $($project.Name)."
        }
        if ($name -match '^(?:protobuf-net|Google\.Protobuf)(?:\.|$)' -and
            $project.Name -ne 'InterfaceDB.Serialization.Protobuf.csproj') {
            throw "Only the Protobuf serializer can reference $($reference.Include) directly. Check $($project.Name)."
        }
        if ($reference.Include -match '^InterfaceDB\.Commercial') {
            throw "Obsolete private package dependency in public project: $($project.Name)"
        }
    }
}
Write-Host "Verified $(@($projects).Count) public projects: all project references stay inside the repository."
