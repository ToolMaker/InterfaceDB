#requires -Version 7.0
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

<#
.SYNOPSIS
Run affected local tests. Use -List to preview, -Watch for subsequent saves,
-Base to include committed changes or -Paths for explicit repository-relative files.
#>
[CmdletBinding(DefaultParameterSetName = 'Git')]
param(
    [Parameter(ParameterSetName = 'Git')][string] $Base = 'HEAD',
    [Parameter(ParameterSetName = 'Files', Mandatory)][string[]] $Paths,
    [Parameter(ParameterSetName = 'Git')][switch] $Watch,
    [Alias('ListOnly')][switch] $List
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$revision = 'HEAD'

function Get-GitPaths([string[]] $Arguments) {
    $result = & git -C $root -c core.quotepath=false @Arguments
    if ($LASTEXITCODE) { throw "Could not determine changes with git $($Arguments[0])." }
    ($result -join [Environment]::NewLine).Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)
}

function Show-FailedMethods([string] $ResultPath) {
    # Quiet dotnet output can omit the name of every failed test. Show method
    # names before cleanup, without printing data-row arguments or assertion data.
    if (!(Test-Path -LiteralPath $ResultPath -PathType Leaf)) { return }
    try {
        $run = ([xml](Get-Content -LiteralPath $ResultPath -Raw)).TestRun
        $failed = @{}
        foreach ($result in $run.Results.UnitTestResult) {
            if ($result.outcome -eq 'Failed') { $failed[$result.testId] = $true }
        }
        $methods = foreach ($test in $run.TestDefinitions.UnitTest) {
            if ($failed.ContainsKey($test.id)) { "$($test.TestMethod.className).$($test.TestMethod.name)" }
        }
        $methods | Sort-Object -Unique | Select-Object -First 12 | ForEach-Object { Write-Host "Failed  $_" }
    } catch {
        Write-Verbose 'Failed to read the test report. Preserving the original test failure.'
    }
}

function Invoke-LocalTests([string[]] $Changes) {
    $before = @{}
    foreach ($change in $Changes) {
        if ($change -notlike '*.csproj') { continue }
        $path = [IO.Path]::GetRelativePath($root, [IO.Path]::GetFullPath($change.Replace('\', '/'), $root)).Replace('\', '/')
        if ($path -match '^\.\./' -or [IO.Path]::IsPathRooted($path)) { continue }
        # A new project, an unavailable base or a mixed edit keeps normal project coverage.
        $tracked = & git -C $root ls-tree -r --name-only $revision -- $path
        if ($LASTEXITCODE -or $tracked -cne $path) { continue }
        $old = & git -C $root show "$($revision):$path"
        if (!$LASTEXITCODE) { $before[$path] = $old -join [char]10 }
    }
    $plan = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $Changes -Before $before)
    if (!$plan.Count) {
        if (!$Watch) { Write-Host 'No affected local test suites.' }
        return
    }
    if ($List) {
        foreach ($item in $plan) {
            $scope = if ($item.Filter) { $item.Filter.Replace('FullyQualifiedName=', '') } else { 'all' }
            if ($scope.Length -gt 160) {
                Write-Verbose "$($item.Suite)  $scope"
                $scope = "$($scope.Split('|').Count) filters (use -Verbose for names)"
            }
            Write-Host "$($item.Suite)  $scope"
        }
        return
    }
    $previous = $env:TEMP, $env:TMP, $env:TMPDIR, $env:UseSharedCompilation
    $parent = if ($IsWindows) { 'C:\Temp' } else { [IO.Path]::GetTempPath() }
    $scratch = [IO.Path]::GetFullPath((Join-Path $parent "InterfaceDB-Tests-$([guid]::NewGuid().ToString('N'))"))
    $null = [IO.Directory]::CreateDirectory($scratch)
    try {
        $env:TEMP = $env:TMP = $env:TMPDIR = $scratch
        # The shared compiler can hold analyzer shadow copies open inside TEMP on Windows.
        $env:UseSharedCompilation = 'false'
        $total = $skipped = 0
        $parts = @{}
        foreach ($item in $plan) {
            $project = Join-Path $root $item.Project
            if ($item.Suite -eq 'Selection') { & $project; continue }
            $log = Join-Path $scratch 'test.log'
            if ($item.Suite -eq 'Integration') {
                & dotnet run -c Release --project $project *> $log
            } else {
                # Long exact-name lists can span multiple commands for the same project.
                # Reuse the binaries from the first command, with a distinct result per part.
                $part = ++$parts[$item.Suite]
                $resultName = "$($item.Suite)-$part.trx"
                $options = @('test', $project, '-c', 'Release', '--nologo', '--verbosity', 'quiet')
                if ($part -gt 1) { $options += '--no-build', '--no-restore' }
                if ($item.Filter) { $options += '--filter', $item.Filter }
                $options += '--results-directory', $scratch, '--logger', "trx;LogFileName=$resultName"
                & dotnet @options -- RunConfiguration.TreatNoTestsAsError=true *> $log
            }
            if ($LASTEXITCODE) {
                Get-Content -LiteralPath $log -Tail 40 | Out-Host
                if ($item.Suite -ne 'Integration') { Show-FailedMethods (Join-Path $scratch $resultName) }
                throw "$($item.Suite) failed. Use -List for the selected tests."
            }
            if ($item.Suite -eq 'Integration') { Write-Host 'Integration harness passed.'; continue }
            $trx = [xml](Get-Content -LiteralPath (Join-Path $scratch $resultName) -Raw)
            $counts = $trx.TestRun.ResultSummary.Counters
            if (!$counts -or [int]$counts.total -eq 0 -or [int]$counts.failed -gt 0) {
                throw "$($item.Suite) did not produce a passing result. Check the selection with -List."
            }
            if ($item.Filter) {
                # A nonempty result can still miss one term of a long filter. Collapse
                # data rows to the declaring method and check both sides of the plan.
                $expected = @($item.Filter.Split('|') | ForEach-Object { $_ -replace '^FullyQualifiedName=', '' })
                $executed = @($trx.TestRun.TestDefinitions.UnitTest.TestMethod | ForEach-Object {
                    "$($_.className).$($_.name)"
                } | Sort-Object -Unique)
                $difference = Compare-Object $expected $executed -CaseSensitive
                if ($difference) {
                    $difference | Select-Object -First 8 | Format-Table -AutoSize | Out-Host
                    throw "$($item.Suite) ran a different set of methods than selected. Check the test names with -List -Verbose."
                }
            }
            # Some MSTest adapters report zero in the summary even when platform
            # checks produce individual NotExecuted rows. Count each case once.
            $skippedRows = $trx.SelectNodes("//*[local-name()='UnitTestResult' and @outcome='NotExecuted']").Count
            $suiteSkipped = [Math]::Max([int]$counts.notExecuted, $skippedRows)
            $total += [int]$counts.passed
            $skipped += $suiteSkipped
            Write-Host "$($item.Suite)  $($counts.passed) passed, $suiteSkipped skipped"
        }
        if ($total + $skipped) { Write-Host "Total  $total passed, $skipped skipped" }
    } finally {
        $env:TEMP, $env:TMP, $env:TMPDIR, $env:UseSharedCompilation = $previous
        $directory = Get-Item -LiteralPath $scratch -Force -ErrorAction SilentlyContinue
        if ($directory -and $directory.FullName -eq $scratch -and !$directory.LinkType -and
            $directory.Name -match '^InterfaceDB-Tests-[0-9a-f]{32}$') {
            [IO.Directory]::Delete($scratch, $true)
        }
    }
}

if ($PSCmdlet.ParameterSetName -eq 'Files') { Invoke-LocalTests $Paths; return }
# Start listening before reading git, so edits during a run are queued.
if ($Watch) {
    $watcher = [IO.FileSystemWatcher]::new($root)
    $watcher.IncludeSubdirectories = $true
    $watcher.NotifyFilter = [IO.NotifyFilters]'LastWrite, FileName'
    $watcher.InternalBufferSize = 65536
    $prefix = "InterfaceDB-$([guid]::NewGuid())-"
    foreach ($kind in 'Changed', 'Created', 'Deleted', 'Renamed', 'Error') {
        Register-ObjectEvent -InputObject $watcher -EventName $kind -SourceIdentifier "$prefix$kind"
    }
    $watcher.EnableRaisingEvents = $true
    Write-Host 'Watching InterfaceDB. Press Ctrl+C to stop.'
}

try {
    $revision = & git -C $root rev-parse --verify --end-of-options "$Base^{commit}"
    if ($LASTEXITCODE) { throw "Invalid base revision '$Base'." }
    $changes = @(Get-GitPaths @('diff', '--no-renames', '--name-only', '-z', $revision, '--'))
    $changes += @(Get-GitPaths @('ls-files', '--others', '--exclude-standard', '-z'))
    while ($true) {
        try { Invoke-LocalTests @($changes | Sort-Object -Unique) }
        catch { if (!$Watch) { throw }; Write-Warning $_.Exception.Message }
        if (!$Watch) { break }
        $changes = @()
        while (!$changes.Count) {
            $null = Wait-Event -SourceIdentifier "$prefix*"
            Start-Sleep -Milliseconds 350
            $changes = @(foreach ($event in Get-Event -SourceIdentifier "$prefix*") {
                Remove-Event -EventIdentifier $event.EventIdentifier
                if ($event.SourceIdentifier -eq "$($prefix)Error") {
                    Write-Warning 'File watcher overflow. Rechecking all standard suites.'
                    'InterfaceDB.sln'
                } else {
                    $event.SourceEventArgs.Name
                    if ($event.SourceEventArgs -is [IO.RenamedEventArgs]) { $event.SourceEventArgs.OldName }
                }
            }) | Where-Object { $_ -and $_ -notmatch '(^|[\\/])(\.git|bin|obj|artifacts|TestResults|\.tmp|\.codex-local|\.vs)[\\/]' }
        }
    }
} finally {
    if ($Watch) {
        $watcher.Dispose()
        Unregister-Event -SourceIdentifier "$prefix*"
        Remove-Event -SourceIdentifier "$prefix*" -ErrorAction SilentlyContinue
    }
}
