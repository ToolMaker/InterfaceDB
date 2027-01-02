#requires -Version 7.0
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

# Also usable for the standalone analyzer, Studio and local development packages.
param([string] $PackageDirectory = 'artifacts/packages')
$ErrorActionPreference = 'Stop'
$approved = & "$PSScriptRoot/Get-LicenseTerms.ps1"
# This list is intentionally independent of pack metadata.
$mitPackages = @('InterfaceDB.Core.Abstractions', 'InterfaceDB.Storage.Abstractions')
$project = 'https://github.com/ToolMaker/InterfaceDB'
$credit = 'Powered by InterfaceDB, originally developed by Ernie Gunning.'
$encoding = [Text.UTF8Encoding]::new($false, $true)

function Read-PackageEntry([string] $Name) {
    $entries = @($archive.Entries | Where-Object FullName -eq $Name)
    if ($entries.Count -ne 1 -or $entries[0].FullName -cne $Name) { throw "Expected one $Name in $($file.Name)." }
    $reader = [IO.StreamReader]::new($entries[0].Open(), $encoding)
    try { return $reader.ReadToEnd().Replace("`r`n", "`n") } finally { $reader.Dispose() }
}

$packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter '*.nupkg' -File)
if (!$packages.Count) { throw "No packages in $PackageDirectory." }
foreach ($file in $packages) {
    $archive = [IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        $spec = @($archive.Entries | Where-Object FullName -match '^[^/]+\.nuspec$')
        if ($spec.Count -ne 1) { throw "Expected one nuspec in $($file.Name)." }
        [xml] $manifest = Read-PackageEntry $spec[0].FullName
        $metadata = $manifest.package.metadata
        $id = [string] $metadata.id
        $isMit = $id -cin $mitPackages
        $kind = if ($isMit) { 'expression' } else { 'file' }
        $value = if ($isMit) { 'MIT' } else { 'LICENSE' }
        if (@($metadata.license).Count -ne 1 -or [string] $metadata.license.type -cne $kind -or
            [string] $metadata.license.'#text' -cne $value) { throw "Expected $kind $value for $id." }
        if ($metadata.authors -cne 'Ernie Gunning' -or $metadata.copyright -cne 'Copyright (c) 2026 Ernie Gunning' -or
            $metadata.projectUrl.TrimEnd('/') -cne $project) { throw "Check project attribution in $id." }

        $names = if ($isMit) { @('LICENSES/MIT.txt') } else { @('LICENSE', 'LICENSES/MIT.txt') }
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName -match '^(?:licen[cs]e(?:[./\\]|$)|licen[cs]es[/\\])' -and $entry.FullName -cnotin $names) {
                throw "Unexpected license entry $($entry.FullName) in $id."
            }
        }
        foreach ($name in $names) {
            if ((Read-PackageEntry $name) -cne $approved[$name]) { throw "$name differs from the source in $id." }
        }

        $readme = [string] $metadata.readme
        if ($readme -cnotin @('README.md','CREDITS.md')) { throw "Missing distribution credit file in $id." }
        $text = Read-PackageEntry $readme
        if ($text -match '\.codex-local|C:[/\\](Users|Code)|AVIATOR_FILE_TO_SEGMENT_HANDOFF') {
            throw "Local-only content found in the public README for $id."
        }
        if ($isMit) {
            if (!$text.Contains("[MIT license]($project/blob/main/LICENSES/MIT.txt)") -or
                !$text.Contains('Licensed under the MIT License.') -or $text.Contains('Licensed under the InterfaceDB Source-Available License')) {
                throw "Incorrect MIT notice in $id."
            }
        } else {
            $linked = $credit.Replace('InterfaceDB,', "[InterfaceDB]($project),")
            if (!$text.Contains("[InterfaceDB Source-Available License 1.0]($project/blob/main/LICENSE)") -or
                !$text.Contains('Licensed under the InterfaceDB Source-Available License 1.0.') -or
                !$text.Contains($linked) -or !$metadata.description.Contains("$credit $project")) {
                throw "Incorrect license or missing distribution credit in $id."
            }
        }
        Write-Host "Verified $id ($value) license and distribution notices."
    } finally { $archive.Dispose() }
}
