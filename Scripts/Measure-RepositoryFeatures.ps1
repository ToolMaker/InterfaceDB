#requires -Version 7.2
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

# Runs one benchmark process at a time. SQL Server access is opt-in.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BinaryDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1, 15)][int]$Rounds = 3,
    [string[]]$Series,
    [ValidateSet('password', 'jwt')][string]$TcpAuthentication = 'password',
    [switch]$IncludeSqlServer,
    [switch]$PlanOnly,
    [switch]$Resume
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($OutputDirectory)
$runner = Join-Path (Resolve-Path -LiteralPath $BinaryDirectory).Path 'StorageBenchmarks.Transactions.dll'
$runnerHash = (Get-FileHash -LiteralPath $runner).Hash
$engineHashes = [ordered]@{}
$directory = Split-Path -LiteralPath $runner
foreach ($dll in @('Idb.Libraries','InterfaceDB.Storage.SegmentCore','InterfaceDB.Storage.AtlasCore',
        'InterfaceDB.Serialization.Protobuf','InterfaceDB.Transport','InterfaceDB.Authentication')) {
    $engineHashes[$dll] = (Get-FileHash -LiteralPath (Join-Path $directory "$dll.dll")).Hash
}
# Older baselines keep these responsibilities in Idb.Libraries and the provider DLLs.
foreach ($dll in @('InterfaceDB.Core.Abstractions', 'InterfaceDB.Core', 'InterfaceDB.Storage.Abstractions',
        'InterfaceDB.Storage.File', 'InterfaceDB.Storage.Memory', 'InterfaceDB.Serialization.MessagePack')) {
    $path = Join-Path $directory "$dll.dll"
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $engineHashes[$dll] = (Get-FileHash -LiteralPath $path).Hash
    }
}
$cases = [Collections.Generic.List[object]]::new()
function Add-Measurement([string]$series, [string]$feature, [string]$indexes, [string[]]$options) {
    if (-not $IncludeSqlServer) {
        $options = @($options | Where-Object { $_ -notin @('--include-sqlserver','--include-sqlserver-dapper','--sql-bulk-copy') })
    }
    $cases.Add([ordered]@{
        Series = $series
        Features = $feature
        Indexes = $indexes
        Arguments = $options
    })
}
$common = @('--sql-comparison','--skip-file','--include-atlas','--cache=MetadataOnly','--compare-serializers','--key-prefixes=8')
$writeThrough = $common + '--segment-durability=WriteThrough'
$sql = @('--include-sqlserver','--include-sqlserver-dapper')
$reads = $writeThrough + @('--records=10000','--iterations=25','--mutation-limit=160','--seed-batch=200','--warmup-ms=2300','--read-probes','--measure-snapshot')
$batch = $writeThrough + @('--records=10000','--insert-batch=200')
foreach ($mode in @('standard','primary')) {
    Add-Measurement 'mixed' 'none' $mode ($reads + $sql)
    Add-Measurement 'batch' 'none' $mode ($batch + $sql + '--sql-bulk-copy')
}
foreach ($feature in @('notifications','all')) {
    Add-Measurement 'mixed' $feature 'standard' ($reads + '--only-interfacedb')
}
# Identical engines in every per-feature trial, including the disabled control.
foreach ($feature in @('none','storage-events','notifications','metrics','traces','maintenance','encryption','all')) {
    Add-Measurement 'feature' $feature 'standard' ($batch + '--only-interfacedb')
}
foreach ($size in @(1024,4096)) {
    Add-Measurement "wide$size" 'none' 'standard' ($writeThrough + @('--records=32768',"--insert-batch=$size",'--include-sqlserver','--sql-bulk-copy'))
}
foreach ($feature in @('none','watchers','notifications','all')) {
    Add-Measurement 'file' $feature 'standard' @('--sql-comparison','--skip-segment','--only-interfacedb','--compare-serializers','--cache=MetadataOnly','--records=512','--iterations=15','--seed-batch=64','--mutation-limit=40','--key-prefixes=8')
}
foreach ($feature in @('none','notifications','all')) {
    $tcp = @('--typed-tcp-comparison',"--auth=$TcpAuthentication",'--records=512','--iterations=15')
    $scope = if ($TcpAuthentication -eq 'jwt') { 'subject' } else { 'shared' }
    Add-Measurement 'tcp-mp' $feature $scope $tcp
    Add-Measurement 'tcp-pb' $feature $scope ($tcp + '--protobuf')
}
# Same measured records per pair. The default strategy gets its own comparison.
Add-Measurement 'single' 'none' 'standard' ($writeThrough + $sql + @('--records=10000','--insert-only'))
Add-Measurement 'flushsingle' 'none' 'standard' ($common + $sql + @('--segment-durability=ExplicitFlush','--records=1000','--insert-only'))
Add-Measurement 'flushbatch' 'none' 'standard' ($common + $sql + @('--segment-durability=ExplicitFlush','--records=1000','--insert-batch=200','--sql-bulk-copy'))
# Optional size comparison at a fixed total volume. Repeat the same SQL controls
# in the same engine order for each feature profile within a group size.
foreach ($size in @(256,4096)) {
    if ("delivery$size" -notin $Series) { continue }
    $options = $writeThrough + @('--records=32768',"--insert-batch=$size",'--include-sqlserver','--sql-bulk-copy')
    if ($size -eq 256) { $options += '--include-sqlserver-dapper' }
    foreach ($feature in @('none','notifications','all')) {
        Add-Measurement "delivery$size" $feature 'standard' $options
    }
}
# Optional diagnostic. Select it explicitly to repeat the 948-object range
# while varying only the feature switches, with no SQL adapters in the process.
if ('range' -in $Series) {
    $query = $writeThrough + @('--only-interfacedb','--queries-only','--query-kind=Range',
        '--records=10000','--iterations=65','--seed-batch=200','--warmup-ms=2300')
    foreach ($feature in @('none','encryption','notifications','metrics,traces',
            'storage-events,notifications,maintenance,metrics,traces','all')) {
        Add-Measurement 'range' $feature 'standard' $query
    }
}
foreach ($selection in $Series) {
    if ($selection -notin $cases.Series) { throw "Unknown series $selection." }
}
$plan = @(foreach ($round in 1..$Rounds) {
    $reverse = $round % 2 -eq 0
    $ordered = $cases.ToArray()
    if ($reverse) { [array]::Reverse($ordered) }
    if ($Series) { $ordered = @($ordered | Where-Object { $_.Series -in $Series }) }
    if ($round % 3 -eq 0 -and $ordered.Length -gt 1) {
        $offset = [Math]::Ceiling($ordered.Length / 3)
        $ordered = $ordered[$offset..($ordered.Length-1)] + $ordered[0..($offset-1)]
    }
    foreach ($item in $ordered) {
        $label = "$($item.Series)-$($item.Features.Replace(',', '+'))-$($item.Indexes)-r$round"
        $flags = $item.Arguments + "--features=$($item.Features)"
        if ($item.Series -notin @('tcp-mp','tcp-pb')) {
            $flags += @("--indexes=$($item.Indexes)","--label=$label")
            if ($reverse) { $flags += '--reverse' }
        }
        [ordered]@{
            Id = $label
            Series = $item.Series
            Features = $item.Features
            Indexes = $item.Indexes
            Round = $round
            Arguments = $flags
        }
    }
})
if ($PlanOnly) {
    ConvertTo-Json -InputObject $plan -Depth 6
    return
}
foreach ($dir in @($root, (Join-Path $root 'data'), (Join-Path $root 'logs'))) {
    [IO.Directory]::CreateDirectory($dir) | Out-Null
}
$planPath = Join-Path $root 'plan.json'
$planJson = [ordered]@{
    HarnessSHA256 = $runnerHash
    EngineSHA256 = $engineHashes
    Cases = $plan
} | ConvertTo-Json -Depth 6
if (Test-Path -LiteralPath $planPath) {
    if (-not $Resume -or [IO.File]::ReadAllText($planPath) -cne $planJson) {
        throw 'Existing plan. Use a new directory or resume the same plan with the same binaries.'
    }
} else { [IO.File]::WriteAllText($planPath, $planJson) }
foreach ($item in $plan) {
    $name = $item.Id
    $target = Join-Path $root "data/$name.json"
    $log = Join-Path $root "logs/$name.log"
    if (Test-Path -LiteralPath $target) {
        if ($Resume -and (Get-Content -LiteralPath $target -Raw | ConvertFrom-Json).Passed) { continue }
        throw "Existing result for $name. Inspect it before retrying."
    }
    if ((Get-FileHash -LiteralPath $runner).Hash -cne $runnerHash) { throw 'The benchmark binary changed.' }
    foreach ($dll in $engineHashes.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $directory "$dll.dll")).Hash -cne $engineHashes[$dll]) {
            throw "Changed engine binary for $dll."
        }
    }
    $flags = $item.Arguments
    Write-Output "$(Get-Date -AsUTC -Format o) Starting $name"
    $startInfo = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    if ($IsWindows) {
        $scratchBase = 'C:\Temp'
        [IO.Directory]::CreateDirectory($scratchBase) | Out-Null
        if ([IO.File]::GetAttributes($scratchBase) -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Unexpected reparse point under the Windows scratch root.'
        }
        $scratch = Join-Path $scratchBase "InterfaceDB-Features-$([guid]::NewGuid().ToString('N'))"
        [IO.Directory]::CreateDirectory($scratch) | Out-Null
        $startInfo.Environment['TMP'] = $scratch
        $startInfo.Environment['TEMP'] = $scratch
    }
    try {
        foreach ($arg in (@($runner) + $flags + "--output=$target")) { $startInfo.ArgumentList.Add($arg) }
        $process = [Diagnostics.Process]::Start($startInfo)
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            $process.WaitForExit()
            [IO.File]::WriteAllText($log, $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult())
            if ($process.ExitCode) { throw "Failed $name. See the corresponding log." }
        }
        finally { $process.Dispose() }
    }
    finally {
        if ($IsWindows) {
            # The runner removes its own stores. Remove only empty direct
            # children of the new scratch directory, including empty .NET temp folders.
            if ([IO.File]::GetAttributes($scratch) -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Unexpected scratch reparse point.'
            }
            foreach ($dir in [IO.Directory]::GetDirectories($scratch)) {
                if (-not ([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) -and
                    [IO.Directory]::GetFileSystemEntries($dir).Length -eq 0) {
                    [IO.Directory]::Delete($dir, $false)
                }
            }
            if ([IO.Directory]::GetFileSystemEntries($scratch).Length -eq 0) {
                [IO.Directory]::Delete($scratch, $false)
            }
            if (Test-Path -LiteralPath $scratch) { Write-Warning "Inspect leftover benchmark files under $scratch." }
        }
    }
    $result = Get-Content -LiteralPath $target -Raw | ConvertFrom-Json
    if (-not $result.Passed -or $result.Metrics.Count -eq 0) { throw "Verification failed for $name." }
    Write-Output "$(Get-Date -AsUTC -Format o) Passed $name ($($result.Metrics.Count) measurements)"
}
