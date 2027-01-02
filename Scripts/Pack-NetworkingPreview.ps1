# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

# An isolated local feed for experimenting with the new contract alongside published packages.
# Keep the release scripts and coordinated release versions independent of this local build.
param(
    [string] $OutputDirectory = 'artifacts/networking-preview',
    [string] $BuildDirectory = 'artifacts/networking-build',
    [switch] $IncludeTransport,
    [ValidateRange(1, 2147483647)][int] $Revision = 3
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'PackageProjects.json') -Raw | ConvertFrom-Json
[xml] $core = Get-Content -LiteralPath (Join-Path $root 'Idb.Libraries/Idb.Libraries.csproj')
$base = [string]$core.Project.PropertyGroup.Version
$version = if ($base.Contains('-')) { "$base.network.$Revision" } else { "$base-network.$Revision" }
$feed = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$build = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BuildDirectory)

$ids = @('InterfaceDB', 'InterfaceDB.Core.Abstractions', 'InterfaceDB.Core', 'InterfaceDB.Serialization.MessagePack',
    'InterfaceDB.Storage.Abstractions', 'InterfaceDB.Storage.File', 'InterfaceDB.Storage.Memory',
    'InterfaceDB.Networking', 'InterfaceDB.Networking.P2P', 'InterfaceDB.Networking.DynamicServers')
if ($IncludeTransport) {
    $ids += 'InterfaceDB.Storage.SegmentCore', 'InterfaceDB.Authentication', 'InterfaceDB.Transport',
        'InterfaceDB.Repositories', 'InterfaceDB.Transport.Repositories'
}
$projects = @($manifest | Where-Object { $_.id -in $ids })
if ($projects.Count -ne $ids.Count) { throw 'Networking preview package manifest is incomplete.' }

# Isolate this build from the standard bin and obj folders, including transitive projects.
$properties = @("-p:Version=$version", "-p:PackageVersion=$version", "-p:ArtifactsPath=$build")
foreach ($project in $projects) {
    & dotnet pack (Join-Path $root $project.project) -c Release --output $feed @properties
    if ($LASTEXITCODE -ne 0) { throw "Failed to pack $($project.id)." }
}
Write-Host "Packed $($projects.Count) local packages at $version into $feed."
