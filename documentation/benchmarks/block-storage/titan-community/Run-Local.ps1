#requires -Version 7.4
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Program,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$ContinueExisting,
    [switch]$IncludeSizeChecks
)
$ErrorActionPreference='Stop'
$newDir=[IO.Path]::GetFullPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($newDir)
$plan=@(
    'smoke 4 full-first'
    'smoke 8 full-first'
    'smoke 16 community-first'
    'scale 4 control'
    'scale 4 full-first'
    'scale 8 community-first'
    'scale 16 full-first'
    'verify 16 community-first'
    'scale 4 community-first'
    'verify 8 full-first'
    'verify 4 community-first'
    'scale 4 full-first'
    'scale 4 control'
    'verify 4 full-first'
    'scale 4 community-first'
    'verify 8 community-first'
    'verify 16 full-first'
    'scale 16 community-first'
    'scale 4 full-first'
    'scale 8 full-first'
    'scale 4 community-first'
)
# Follow-up specified after the initial series. Preserve every earlier result.
# Balance process count at 10,000 records for all block sizes. Controls are excluded from edition ratios.
if ($IncludeSizeChecks) {
    $plan+=@(
        'scale 16 control'
        'scale 8 full-first'
        'scale 16 community-first'
        'scale 8 control'
        'scale 16 full-first'
        'scale 8 community-first'
        'scale 8 control'
        'scale 16 full-first'
        'scale 8 community-first'
        'scale 16 control'
        'scale 8 full-first'
        'scale 16 community-first'
    )
}
for($i=0; $i -lt $plan.Count; $i++){
    $mode,$kib,$setup=$plan[$i] -split ' '
    $name='titan-{0:00}-{1}-{2}-{3}' -f ($i+1),$mode,$kib,$setup
    $path=Join-Path $newDir "$name.json"
    if($ContinueExisting -and (Test-Path -LiteralPath $path)){
        $data=Get-Content -Raw -LiteralPath $path|ConvertFrom-Json
        if($data.Size -ne $mode -or $data.Full.BlockSize -ne [int]$kib*1024 -or $data.Setup -ne $setup -or
            $data.VerifiedOnReopenPerStore -ne $data.Records){throw "Unverified earlier result at $path"}
        Write-Host "Keeping $name"
        continue
    }
    Write-Host "$([DateTime]::UtcNow.ToString('s')) Starting $name"
    & dotnet $Program titan $path $mode $kib $setup
    if($LASTEXITCODE){throw "Failed $name"}
}
Write-Host 'Finished all local comparisons'
