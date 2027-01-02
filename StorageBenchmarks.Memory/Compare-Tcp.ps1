#requires -Version 7.2
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

[CmdletBinding()]
param(
    [ValidateRange(128,10000)][int]$Records = 128,
    [ValidateSet('InterfaceDB','Redis','Valkey','Garnet')][string[]]$Providers = @('InterfaceDB','Redis','Valkey','Garnet'),
    [ValidateSet('MemoryOnly','Indexed','WriteBehind','WriteThrough')][string[]]$Profiles = @('MemoryOnly','Indexed','WriteBehind','WriteThrough'),
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$UseScalarCache,
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (!$IsWindows) { throw 'Use Windows PowerShell 7 with Docker Desktop in Linux mode.' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
$publish = Join-Path $PSScriptRoot 'bin/Release/net10.0/publish'
$runtime = 'mcr.microsoft.com/dotnet/aspnet@sha256:222759b391a1aaf241166672c8f99b2d4ada452e7b5319f3c6e8f265a37b5ad4'
$images = @{
    InterfaceDB = $runtime
    Redis = 'redis@sha256:7c001f908c1ff6b7cb87fabf75dce17abea4de0f4a4a1e26d94a43a7c2a4ddb2'
    Valkey = 'valkey/valkey@sha256:63acba13b60aa26caba528dd1db935fc635607daf043cd49f76162187059784c'
    Garnet = 'ghcr.io/microsoft/garnet@sha256:d12089f11bf545cb00e4e7ce52bff28a5efd45cc660e0c1a0af2fadd98777f61'
}
$versions = @{ InterfaceDB='InterfaceDB working tree'; Redis='8.12.2'; Valkey='9.2.2'; Garnet='2.2.15' }
$parent = 'C:\Temp\InterfaceDB-MemoryTcp'
$run = [guid]::NewGuid().ToString('N')
$lab = Join-Path $parent $run
$server = Join-Path $lab 'server'
$client = Join-Path $lab 'client'
if (Test-Path -LiteralPath $lab) { throw 'Unexpected benchmark path.' }
[void][IO.Directory]::CreateDirectory($parent)
if ((Get-Item -LiteralPath $parent).LinkTarget -or (Get-Item -LiteralPath 'C:\Temp').LinkTarget) { throw 'Unexpected link.' }
[void][IO.Directory]::CreateDirectory($server)
[void][IO.Directory]::CreateDirectory($client)

function Write-FixtureFile([string]$Directory,[string]$Name,[string]$Value) {
    [IO.File]::WriteAllText((Join-Path $Directory $Name), $Value, [Text.UTF8Encoding]::new($false))
}
function Invoke-ContainerCommand {
    $result = & docker @args
    if ($LASTEXITCODE) { throw "Container command '$($args[0])' failed with code $LASTEXITCODE." }
    $result
}
function New-ConnectionMaterial {
    $key = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=localhost', $key, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $san.AddDnsName('localhost')
        $san.AddIpAddress([Net.IPAddress]::Loopback)
        $request.CertificateExtensions.Add($san.Build())
        $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddHours(3))
        try {
            foreach ($path in @($client, $server)) {
                Write-FixtureFile $path 'cert.pem' $cert.ExportCertificatePem()
                Write-FixtureFile $path 'secret' $secret
            }
            Write-FixtureFile $server 'key.pem' $key.ExportPkcs8PrivateKeyPem()
            [IO.File]::WriteAllBytes((Join-Path $server 'server.pfx'),
                $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $secret))
        } finally { $cert.Dispose() }
    } finally { $key.Dispose() }
}
function Get-HostArguments([string]$Provider, [string]$Profile) {
    $image = $images[$Provider]
    $persist = $Profile -in 'WriteThrough','WriteBehind'
    if ($Provider -eq 'InterfaceDB') {
        return @('-v', "$($publish):/app:ro", '-e', 'IDB_ISOLATED_MEMORY_FIXTURE=1', '-e', 'DOTNET_TieredCompilation=0',
            '-e', "IDB_FIXTURE_SCALAR_CACHE=$([int]$UseScalarCache.IsPresent)",
            $image, 'dotnet', '/app/StorageBenchmarks.Memory.dll', 'serve', $Profile)
    }
    if ($Provider -eq 'Garnet') {
        $config = @("requirepass $secret", 'tls-port 6379', 'tls-cert-file /lab/server.pfx', "tls-key-file-pass $secret", 'tls-auth-clients no')
        Write-FixtureFile $server 'garnet.conf' ($config -join [char]10)
        $options = @($image, '--config-import-path', '/lab/garnet.conf', '--config-import-format', 'RedisConf',
            '--auth', 'Password', '--tls', '--bind', '127.0.0.1', '--port', '6379',
            '--memory', '128m', '--page', '1m', '--index', '16m', '--no-obj')
        if ($persist) {
            $options += @('--aof', '--aof-memory', '32m', '--aof-page-size', '4m', '--recover',
                '--checkpointdir', '/tmp/idb')
            if ($Profile -eq 'WriteThrough') { $options += @('--aof-commit-freq', '0', '--aof-commit-wait') }
            else { $options += @('--aof-commit-freq', '1000') }
        }
        return $options
    }
    $executable = if ($Provider -eq 'Redis') { 'redis-server' } else { 'valkey-server' }
    $config = @('bind 127.0.0.1','port 0','tls-port 6379','tls-auth-clients no','tls-cert-file /lab/cert.pem',
        'tls-key-file /lab/key.pem','tls-ca-cert-file /lab/cert.pem', "requirepass $secret", 'dir /data', 'save ""')
    if ($persist) {
        $config += 'appendonly yes'
        $config += if ($Profile -eq 'WriteThrough') { 'appendfsync always' } else { 'appendfsync everysec' }
    } else { $config += 'appendonly no' }
    if ($Profile -eq 'Indexed') {
        $config += @('loadmodule /usr/local/lib/redis/modules/rejson.so','loadmodule /usr/local/lib/redis/modules/redisearch.so')
    }
    Write-FixtureFile $server 'server.conf' ($config -join [char]10)
    return @('--entrypoint', $executable, $image, '/lab/server.conf')
}
function Invoke-FixtureClient([string]$Action) {
    $arguments = @('run','--rm','--network',"container:$container",'-v',"$($client):/lab:ro",'-v',"$($publish):/app:ro",
        '-v',"$($output):/results",'-e','DOTNET_TieredCompilation=0',$runtime,'dotnet',
        '/app/StorageBenchmarks.Memory.dll',$Action,$name,$Records,'/results')
    Invoke-ContainerCommand @arguments
}
function Remove-OwnedFiles([IO.DirectoryInfo]$Directory) {
    if ($Directory.LinkTarget -or $Directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected link.' }
    foreach ($entry in $Directory.EnumerateFileSystemInfos()) {
        if ($entry.LinkTarget -or $entry.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected link.' }
        if ($entry -is [IO.DirectoryInfo]) { Remove-OwnedFiles $entry } else { $entry.Delete() }
    }
    $Directory.Delete()
}
$original = @($env:TEMP,$env:TMP,$env:TMPDIR)
try {
    $env:TEMP=$env:TMP=$env:TMPDIR=$lab
    if (!$NoBuild) {
        dotnet publish $PSScriptRoot -c Release -o $publish -v:q
        if ($LASTEXITCODE) { throw 'Publish failed.' }
    }
    if (!(Test-Path -LiteralPath "$publish/StorageBenchmarks.Memory.dll")) { throw 'Missing benchmark executable.' }
    $secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    New-ConnectionMaterial
    [void][IO.Directory]::CreateDirectory($output)
    foreach ($profile in $Profiles) {
        foreach ($provider in $Providers) {
            if ($profile -eq 'Indexed' -and $provider -notin 'InterfaceDB','Redis') { continue }
            $name = "$provider-$profile"
            if ((Test-Path -LiteralPath "$output/$name.json") -or (Test-Path -LiteralPath "$output/restart/$name.json")) {
                throw "Output already exists for $name."
            }
            Write-FixtureFile $client version $versions[$provider]
            Write-FixtureFile $client scalar ([string][int]($provider -eq 'InterfaceDB' -and $UseScalarCache.IsPresent))
            $container = $null
            try {
                $options = @('run','-d','--network','none','--label',"idb.memory.fixture=$run",'-v',"$($server):/lab:ro")
                $options += Get-HostArguments $provider $profile
                $container = Invoke-ContainerCommand @options
                if ($container -notmatch '^[a-f0-9]{64}$') { throw 'Invalid container id.' }
                Write-Host "Testing $name"
                Invoke-FixtureClient 'tcp'
                if ($profile -in 'WriteBehind','WriteThrough') {
                    # No disposal or graceful shutdown. Reopen the same private data after the boundary.
                    $null = Invoke-ContainerCommand kill --signal KILL $container
                    $null = Invoke-ContainerCommand start $container
                    Invoke-FixtureClient 'recover'
                }
            } catch {
                if ($container -match '^[a-f0-9]{64}$') {
                    & docker logs --tail 10 $container 2>&1 | ForEach-Object { Write-Host "$_".Replace($secret, '[redacted]') }
                }
                throw
            } finally {
                if ($container -match '^[a-f0-9]{64}$') {
                    $label = Invoke-ContainerCommand inspect --format '{{index .Config.Labels "idb.memory.fixture"}}' $container
                    if ($label -ne $run) { throw 'Container ownership mismatch.' }
                    $null = Invoke-ContainerCommand rm -f -v $container
                }
            }
        }
    }
} finally {
    $env:TEMP,$env:TMP,$env:TMPDIR = $original
    $owned = [IO.DirectoryInfo]::new($lab)
    if ($owned.FullName -ne (Join-Path $parent $run) -or $owned.Parent.FullName -ne $parent -or $owned.Parent.LinkTarget) {
        throw 'Invalid scratch path.'
    }
    Remove-OwnedFiles $owned
}
