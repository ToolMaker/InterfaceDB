#requires -Version 7.0
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

# Run every container suite against one fresh Linux host image. No publication.
[CmdletBinding()]
param([string] $ResultsDirectory = 'artifacts/container-results')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$platform = & docker info --format '{{.OSType}}'
if ($LASTEXITCODE -or $platform -ne 'linux') { throw 'These tests require Docker with Linux containers.' }
& docker image inspect quay.io/keycloak/keycloak:26.7.1 --format '{{.Id}}'
if ($LASTEXITCODE) { throw 'Pull quay.io/keycloak/keycloak:26.7.1 before running the container suites.' }

$id = [guid]::NewGuid().ToString('N')
$image = "interfacedb-test:$id"
$hostProject = Join-Path $root 'samples/InterfaceDB.TcpStore.Host'
$context = Join-Path $root "artifacts/test-host-$id"
$previous = $env:IDB_TYPED_TEST_IMAGE, $env:IDB_DOCKER_TEST_IMAGE
$built = $false
$previousCompiler = $env:UseSharedCompilation
try {
    $env:UseSharedCompilation = 'false'
    & dotnet publish "$hostProject/InterfaceDB.TcpStore.Host.csproj" -c Release -r linux-x64 --self-contained false /p:UseAppHost=false -o $context
    if ($LASTEXITCODE) { throw 'Building the Linux test host failed.' }
    & docker build --file "$hostProject/docker/Dockerfile" --tag $image $context
    if ($LASTEXITCODE) { throw 'Building the test image failed.' }
    $built = $true
    $env:IDB_TYPED_TEST_IMAGE = $env:IDB_DOCKER_TEST_IMAGE = $image
    foreach ($project in (Get-Content "$PSScriptRoot/ContainerTestProjects.json" -Raw | ConvertFrom-Json)) {
        # One project intentionally lives outside the solution. Restore and build it here too.
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        & dotnet test (Join-Path $root $project) -c Release --logger "trx;LogFileName=$name.trx" --results-directory $ResultsDirectory -- RunConfiguration.TreatNoTestsAsError=true
        if ($LASTEXITCODE) { throw "Container tests failed: $project" }
    }
} finally {
    $env:UseSharedCompilation = $previousCompiler
    $env:IDB_TYPED_TEST_IMAGE, $env:IDB_DOCKER_TEST_IMAGE = $previous
    if ($built) { & docker image rm $image | Out-Null }
    $directory = Get-Item -LiteralPath $context -Force -ErrorAction SilentlyContinue
    if ($directory -and $directory.FullName -eq $context -and !$directory.LinkType -and
        $directory.Parent.FullName -eq (Join-Path $root 'artifacts') -and !$directory.Parent.LinkType) {
        [IO.Directory]::Delete($context, $true)
    }
}
