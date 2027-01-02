#requires -Version 7.0
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$terms = @{}
# Check approved texts even when a modified original and every packed copy agree.
$digests = @{
    'LICENSE' = 'F3043C9F5443CADC93B8F1CD74A5632270E95389B7EC719B9D3827C54E95DD75'
    'LICENSES/MIT.txt' = '531BFA3B46A09D5940E5A4BE08027A951BC49FD3C970883F801095B6264ECD0B'
    'LICENSES/Microsoft.Maui.Templates.txt' = 'CFC21F5E8BD655AE997EEC916138B707B1D290B83272C02A95C9F821B8C87310'
}
foreach ($path in $digests.Keys) {
    $text = $utf8.GetString([IO.File]::ReadAllBytes((Join-Path $root $path))).Replace("`r`n", "`n")
    $terms[$path] = $text
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($hash.ComputeHash($utf8.GetBytes($text))).Replace('-', '') }
    finally { $hash.Dispose() }
    if ($actual -cne $digests[$path]) { throw "Unrecognized terms in $path. Review the text and its scope." }
}
return $terms
