# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

param([string] $ResultsDirectory = 'artifacts/test-results')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
foreach ($project in (Get-Content (Join-Path $PSScriptRoot 'TestProjects.json') -Raw | ConvertFrom-Json)) {
    $name = [IO.Path]::GetFileNameWithoutExtension($project)
    & dotnet test (Join-Path $root $project) -c Release --no-build --no-restore --logger "trx;LogFileName=$name.trx" --results-directory $ResultsDirectory -- RunConfiguration.TreatNoTestsAsError=true
    if ($LASTEXITCODE -ne 0) { throw "Tests failed: $project" }
}
