param(
    [string] $PackageDirectory = 'artifacts/packages',
    [string] $Version = '1.0.0-preview.22'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$expected = @{}
foreach ($project in (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'PackageProjects.json') -Raw | ConvertFrom-Json)) {
    $expected[$project.id] = $project.assembly
}
$allowedDependencies = @($expected.Keys) + @('MessagePack', 'Microsoft.Extensions.DependencyInjection', 'Microsoft.Extensions.DependencyInjection.Abstractions', 'Microsoft.Extensions.Logging.Abstractions', 'Microsoft.IdentityModel.JsonWebTokens', 'RadixForge', 'System.IO.Hashing')
# Check the packed manifests too. A redundant reference can pull a sibling engine
# into an application even when its classes never appear in the compiled assembly.
$logDependencies = @('InterfaceDB', 'InterfaceDB.Core', 'InterfaceDB.Storage.Abstractions', 'InterfaceDB.Storage.File')
$moduleDependencies = @{
    'InterfaceDB.Core.Abstractions'    = @()
    'InterfaceDB.Core'                 = @('InterfaceDB.Core.Abstractions')
    'InterfaceDB.Storage.Abstractions' = @()
    'InterfaceDB.Storage.File'         = @('InterfaceDB.Storage.Abstractions')
    'InterfaceDB.Storage.Memory'       = @('InterfaceDB.Storage.Abstractions')
    'InterfaceDB'                      = @('InterfaceDB.Core.Abstractions', 'InterfaceDB.Core',
        'InterfaceDB.Storage.Abstractions', 'InterfaceDB.Storage.File', 'InterfaceDB.Storage.Memory')
    'InterfaceDB.Storage.SegmentCore'  = $logDependencies
    'InterfaceDB.Storage.Atlas'        = $logDependencies
}
$licenseText = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../LICENSE') -Raw).Replace("`r`n", "`n").Trim()
$packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter '*.nupkg' -File)
if ($packages.Count -ne $expected.Count) { throw "Expected exactly $($expected.Count) public packages, found $($packages.Count)." }
$seen = @{}
foreach ($package in $packages) {
    $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $specs = @($archive.Entries | Where-Object { $_.FullName -match '^[^/]+\.nuspec$' })
        if ($specs.Count -ne 1) { throw "Expected one nuspec in $($package.Name)." }
        $reader = [IO.StreamReader]::new($specs[0].Open())
        try { [xml] $spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $metadata = $spec.package.metadata
        $id = [string] $metadata.id
        if (!$expected.ContainsKey($id) -or $seen.ContainsKey($id)) { throw "Unexpected or duplicate package: $id" }
        $seen[$id] = $true
        if ([string] $metadata.version -ne $Version) { throw "Unexpected version for $id." }
        if ([string] $metadata.license.type -ne 'expression' -or [string] $metadata.license.'#text' -ne 'MIT') {
            throw "Expected an explicit MIT license for $id."
        }
        $libraries = @($archive.Entries | Where-Object { $_.FullName -like '*.dll' })
        if ($libraries.Count -ne 1 -or $libraries[0].FullName -ne "lib/net10.0/$($expected[$id])") {
            throw "Unexpected packaged assembly inventory in $id."
        }
        $isProtobuf = $id -eq 'InterfaceDB.Serialization.Protobuf'
        $schema = $archive.GetEntry('schemas/envelope.proto')
        if ($isProtobuf -and $null -eq $schema) { throw "Missing Protobuf envelope schema in $id." }
        if ($isProtobuf) {
            $reader = [IO.StreamReader]::new($schema.Open())
            try { $packagedSchema = $reader.ReadToEnd().Replace("`r`n", "`n") } finally { $reader.Dispose() }
            $expectedSchema = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../src/InterfaceDB.Serialization.Protobuf/envelope.proto') -Raw).Replace("`r`n", "`n")
            if ($packagedSchema -cne $expectedSchema) { throw "Protobuf envelope schema differs in $id." }
        }
        $isAuthentication = $id -eq 'InterfaceDB.Authentication'
        if ($isAuthentication) {
            $crypto = @($metadata.dependencies.group.dependency | Where-Object id -eq 'Microsoft.Bcl.Cryptography')
            if ($crypto.Count -ne 1 -or [string] $crypto[0].version -notin @('10.0.16', '[10.0.16, )')) {
                throw "Expected the patched Microsoft.Bcl.Cryptography minimum in $id."
            }
        }
        $dependencies = @($metadata.dependencies.group.dependency | Where-Object { $_.id })
        $radix = @($dependencies | Where-Object id -eq 'RadixForge')
        if ($id -eq 'InterfaceDB.Core') {
            if ($radix.Count -ne 1 -or [string] $radix[0].version -notin @('1.2.0', '[1.2.0, )')) {
                throw 'InterfaceDB.Core must carry the RadixForge 1.2.0 minimum.'
            }
        } elseif ($radix.Count) {
            throw "Only InterfaceDB.Core should reference RadixForge directly. Check $id."
        }
        if ($moduleDependencies.ContainsKey($id)) {
            $required = $moduleDependencies[$id]
            $actual = @($dependencies | Where-Object { $_.id -like 'InterfaceDB*' } | ForEach-Object { $_.id })
            if ((($actual | Sort-Object) -join ',') -ne (($required | Sort-Object) -join ',')) {
                throw "Unexpected module dependencies in $id. Expected [$($required -join ', ')], found [$($actual -join ', ')]."
            }
        }
        if ($id -eq 'InterfaceDB.Networking') {
            if ($dependencies.Count -ne 1 -or $dependencies[0].id -ne 'InterfaceDB') {
                throw 'The shared networking library must depend on core alone.'
            }
        } elseif ($id -in 'InterfaceDB.Networking.P2P', 'InterfaceDB.Networking.DynamicServers') {
            if ($dependencies.Count -ne 1 -or $dependencies[0].id -ne 'InterfaceDB.Networking') {
                throw "Networking profiles must depend only on the shared networking library: $id."
            }
        } elseif ($dependencies | Where-Object { $_.id -like 'InterfaceDB.Networking*' }) {
            throw "The optional network manager was pulled into $id."
        }
        foreach ($dependency in $metadata.dependencies.group.dependency) {
            if ($isAuthentication -and [string] $dependency.id -eq 'Microsoft.Bcl.Cryptography') { continue }
            if ($isProtobuf -and [string] $dependency.id -eq 'protobuf-net') { continue }
            if ([string] $dependency.id -notin $allowedDependencies) { throw "Unexpected dependency in ${id}: $($dependency.id)" }
            if ($expected.ContainsKey([string] $dependency.id) -and [string] $dependency.version -notin @($Version, "[$Version, )", "[$Version]")) {
                throw "Uncoordinated InterfaceDB dependency in ${id}: $($dependency.id) $($dependency.version)"
            }
        }
        $readme = @($archive.Entries | Where-Object FullName -eq 'README.md')
        if ($readme.Count -ne 1) { throw "Expected one public README in $id." }
        $reader = [IO.StreamReader]::new($readme[0].Open())
        try { $readmeText = $reader.ReadToEnd() } finally { $reader.Dispose() }
        if ($readmeText -match '(?i)\.codex-local|C:[/\\](Users|Code)|AVIATOR_FILE_TO_SEGMENT_HANDOFF') {
            throw "Local-only content found in the public README for $id."
        }
        $license = @($archive.Entries | Where-Object FullName -eq 'LICENSE')
        if ($license.Count -ne 1) { throw "Expected the standard MIT LICENSE in $id." }
        $reader = [IO.StreamReader]::new($license[0].Open())
        try { $packedLicense = $reader.ReadToEnd().Replace("`r`n", "`n").Trim() } finally { $reader.Dispose() }
        if ($packedLicense -ne $licenseText) { throw "License text differs in $id." }
        foreach ($entry in $archive.Entries) {
            if ($isProtobuf -and $entry.FullName -ceq 'schemas/envelope.proto') { continue }
            if ($entry.FullName -notmatch '^(lib/net10\.0/[^/]+\.dll|README\.md|LICENSE|[^/]+\.nuspec|\[Content_Types\]\.xml|_rels/\.rels|package/services/metadata/core-properties/[^/]+\.psmdcp|\.signature\.p7s)$') {
                throw "Unexpected package content in ${id}: $($entry.FullName)"
            }
        }
        Write-Host "Verified public package: $id $Version (MIT; one allowed assembly)."
    } finally { $archive.Dispose() }
}
