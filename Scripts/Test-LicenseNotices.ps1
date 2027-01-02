#requires -Version 7.0
# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

<#
.SYNOPSIS
Check the working tree, including new, non-ignored files. No network or Git history needed.
.DESCRIPTION
Review ownership and NOTICE.md first. -Apply only adds a missing first-party header.
It never rewrites an existing notice, a mapped file or an unknown file type.
#>
[CmdletBinding(SupportsShouldProcess)]
param([switch] $Apply, [switch] $Inventory)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$ordinal = [StringComparison]::Ordinal
$project = 'https://github.com/ToolMaker/InterfaceDB'
$default = 'LICENSE'
$mit = 'LICENSES/MIT.txt'
$maui = 'LICENSES/Microsoft.Maui.Templates.txt'

# Keep this list independent of the path map and of package declarations. A glob in
# the transport root must never encompass a nested server project or a sibling package.
function Get-Terms([string] $Path) {
    if ($Path -cmatch '^(?:src/InterfaceDB\.(?:Core|Storage)\.Abstractions|Idb\.Libraries/Abstraction|InterfaceDB\.Transport/Repositories|samples|documentation/examples)/' -or
        $Path -cmatch '^InterfaceDB\.Transport/(?:Accounts/TcpAccountClient|TcpEncodedEnvelopeStore[^/]*|TransportContracts|EncodedStoreContracts|ContractDescriptor)\.cs$' -or
        $Path -cin @('src/InterfaceDB.Serialization.Protobuf/envelope.proto', 'LICENSES/MIT.txt')) {
        return $mit
    }
    return $default
}

$approved = & "$PSScriptRoot/Get-LicenseTerms.ps1"

function New-Header([string] $Path, [string] $Terms, [string] $Years, [string] $Newline) {
    $ext = [IO.Path]::GetExtension($Path)
    $license = if ($Terms -ceq $mit) { 'MIT License' } else { 'InterfaceDB Source-Available License 1.0' }
    $rights = if ($Terms -ceq $default) { ' All rights reserved.' } else { '' }
    $lines = @(
        "Copyright (c) $Years Ernie Gunning.$rights"
        ''
        "Licensed under the $license."
        "See $Terms in the project root for license terms."
        if ($Path -cmatch '^apps/InterfaceDB\.Studio\.Maui/(?:Platforms/|MauiProgram\.cs$|InterfaceDB\.Studio\.Maui\.csproj$|wwwroot/index\.html$)') {
            'Applies to InterfaceDB changes only. Original .NET MAUI template portions'
            'retain the MIT terms in LICENSES/Microsoft.Maui.Templates.txt.'
        }
        if ($Terms -ceq $default -and $ext -eq '.md') { 'Sample code in guides is under the MIT License in LICENSES/MIT.txt.' }
        ''
        $project
    )
    $header = switch -Regex ($ext) {
        '^\.(cs|js|proto)$' { $lines.ForEach({ "// $_".TrimEnd() }) }
        '^\.(ps1|psd1|py|sh|ya?ml|gitignore|gitattributes)$' { $lines.ForEach({ "# $_".TrimEnd() }) }
        '^\.(csproj|props|targets|slnx|md|html|svg|xaml|xml|plist|manifest|appxmanifest|xcprivacy)$' {
            '<!--'; $lines; '-->'
        }
        '^\.razor$' { '@*'; $lines; '*@' }
        '^\.css$' { '/*'; $lines; '*/' }
        default {
            if ([IO.Path]::GetFileName($Path) -cne 'Dockerfile') { throw "Unclassified format in $Path. Review placement in NOTICE.md." }
            $lines.ForEach({ "# $_".TrimEnd() })
        }
    }
    return ($header -join $Newline) + $Newline + $Newline
}

function Get-PreambleLength([string] $Text) {
    # File-based C# programs have a sequence of #: directives. XML declarations,
    # script interpreters, PowerShell requirements and HTML doctypes must remain first.
    $pattern = '\A\uFEFF?(?:(?:#!|#:|#requires\b|<\?xml\b|<!doctype\b|@charset\b)[^\r\n]*\r?\n)*'
    return [regex]::Match($Text, $pattern, 'IgnoreCase').Length
}

function Assert-ProjectLicense([string] $Path, [string] $Terms, [string] $Content) {
    [xml] $xml = $Content.TrimStart([char]0xFEFF)
    $declared = $xml.SelectNodes('//PackageLicenseFile|//PackageLicenseExpression|//PackageLicenseUrl')
    if (!$declared.Count -and $xml.SelectSingleNode('//IsPackable[.="false"]')) { return }
    $expected = if ($Terms -ceq $mit) { 'PackageLicenseExpression=MIT' } else { 'PackageLicenseFile=LICENSE' }
    if ($declared.Count -ne 1 -or "$($declared[0].Name)=$($declared[0].InnerText)" -cne $expected) {
        throw "Expected $expected in $Path."
    }
    foreach ($author in $xml.SelectNodes('//Authors')) {
        if ($author.InnerText -cne 'Ernie Gunning') { throw "Conflicting package author in $Path." }
    }
    foreach ($copyright in $xml.SelectNodes('//Copyright')) {
        if ($copyright.InnerText -cne 'Copyright (c) 2026 Ernie Gunning') { throw "Conflicting package copyright in $Path." }
    }
}

# Read the human-readable notice table. Only * and ? are wildcards, and neither
# crosses a directory separator. Overlap, dead rows and stale origin paths are errors.
$notice = [IO.File]::ReadAllText((Join-Path $root 'NOTICE.md'), $utf8)
$map = foreach ($line in $notice.Split("`n")) {
    if (!$line.StartsWith('| `', $ordinal)) { continue }
    if ($line -cnotmatch '^\| `([^`]+)` \| (2025|2025-2026|2026|Upstream) \| ([^ ]+) \| (.+) \|\s*$') {
        throw "Malformed notice row $line"
    }
    $pattern = [regex]::Escape($Matches[1]).Replace('\*', '[^/]*').Replace('\?', '[^/]')
    [pscustomobject]@{ Pattern = [regex]"^$pattern\z"; Path = $Matches[1]; Years = $Matches[2]; Terms = $Matches[3]; Count = 0 }
}
$origins = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($year in '2025', '2027') {
    $block = [regex]::Match($notice, '(?s)<summary>Files with ' + $year + ' origins</summary>\s*```text\r?\n(.+?)\r?\n```')
    if (!$block.Success) { throw "Missing $year origin list in NOTICE.md." }
    $label = if ($year -eq '2025') { '2025-2026' } else { $year }
    foreach ($path in ($block.Groups[1].Value -split '\r?\n')) {
        if (!$origins.TryAdd($path, $label)) { throw "Duplicate origin in NOTICE.md for $path." }
    }
}

# Do not traverse ignored directories or follow links out of the source tree.
$names = & git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard -z
if ($LASTEXITCODE -or !$names) { throw 'A source checkout with a Git inventory is required.' }
$inventoryRows = [Collections.Generic.List[object]]::new()
$changes = [Collections.Generic.List[object]]::new()
$errors = [Collections.Generic.List[string]]::new()
$checked = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$markers = '(?im)^\s*(?:(?://+|#|;|/\*+|\*|<!--|@\*)\s*)?(?:copyright\s*(?:\(c\)|©|\d{4})|©\s*\d{4}|(?:SPDX-(?:FileCopyrightText|License-Identifier)|licen[cs]e)\s*:|licen[cs]ed under\b|MIT License\s*$|InterfaceDB Source-Available License \d[\d.]*\s*$)'
foreach ($path in ($names -split "`0")) {
    if (!$path) { continue }
    if ($path -cmatch '^(?:\.codex-local/|AGENTS\.md$)' -or $path -match '[\r\n]') { throw 'Private or unsupported name in the Git inventory.' }
    $file = Join-Path $root $path
    for ($node = $file; $node -cne $root -and $checked.Add($node); $node = Split-Path -Parent $node) {
        if ([IO.Path]::Exists($node) -and ([IO.File]::GetAttributes($node) -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to follow a link at $path."
        }
    }
    if (![IO.File]::Exists($file)) { continue } # A working-tree deletion
    $terms = Get-Terms $path
    $mappings = @($map.Where({ $_.Pattern.IsMatch($path) }))
    $original = $utf8.GetString([IO.File]::ReadAllBytes($file))
    $years = '2026'
    if ($origins.ContainsKey($path)) {
        $years = $origins[$path]
        [void]$origins.Remove($path)
    }
    if ($mappings.Count) {
        $row = $mappings[0]
        if ($row.Years -ceq 'Upstream') {
            if ($row.Path -cne $path -or ($path -cne $maui -and !$path.StartsWith('apps/InterfaceDB.Studio.Maui/Platforms/', $ordinal))) {
                throw "Unreviewed upstream path $path."
            }
            $terms = $maui
        }
        if ($mappings.Count -ne 1 -or $row.Terms -cne $terms -or $years -ne '2026') {
            throw "Duplicate or conflicting path mapping for $path."
        }
        $row.Count++
        $years = $row.Years
        $coverage = 'Mapped'
        if (!$approved.ContainsKey($path) -and $original -match $markers) { $errors.Add("Conflicting inline notice on mapped file $path") }
    } else {
        $coverage = 'Inline'
        if ($original.Contains([char]0)) { throw "Binary content needs a path notice for $path." }
        $newline = if ($original -match '\r?\n') { $Matches[0] } else { "`n" }
        $offset = Get-PreambleLength $original
        $header = New-Header $path $terms $years $newline
        $body = $original.Substring($offset)
        if ($body.StartsWith($header, $ordinal)) {
            if ($body.Substring($header.Length) -match $markers) { $errors.Add("Duplicate or conflicting notice in $path") }
        } elseif ($body -match $markers) {
            $errors.Add("Unexpected or conflicting notice in $path")
        } else {
            $changes.Add([pscustomobject]@{ Path = $path; File = $file; Before = $original; After = $original.Insert($offset, $header) })
        }
        if ($path.EndsWith('.csproj', $ordinal)) { Assert-ProjectLicense $path $terms $original }
    }
    $inventoryRows.Add([pscustomobject]@{ Path = $path; Terms = $terms; Years = $years; Coverage = $coverage })
}
foreach ($row in $map) { if (!$row.Count) { $errors.Add("Unused mapping in NOTICE.md for $($row.Path)") } }
foreach ($path in $origins.Keys) { $errors.Add("Unused origin in NOTICE.md for $path") }
if ($errors.Count) { throw ($errors -join "`n") }
if (!$Apply -and $changes.Count) {
    $first = ($changes | Select-Object -First 12 -ExpandProperty Path) -join ', '
    throw "Missing $($changes.Count) file notices. Review before using -Apply. First affected paths include $first."
}
foreach ($change in $changes) {
    if (!$PSCmdlet.ShouldProcess($change.Path, 'Add missing license header')) { continue }
    if (!$utf8.GetString([IO.File]::ReadAllBytes($change.File)).Equals($change.Before, $ordinal)) {
        throw "Concurrent edit detected in $($change.Path). No overwrite attempted."
    }
    [IO.File]::WriteAllText($change.File, $change.After, $utf8)
}
if ($Inventory) { return $inventoryRows }
$inventoryRows | Group-Object Terms,Coverage | Sort-Object Name | ForEach-Object { Write-Host "$($_.Name)  $($_.Count)" }
Write-Host "Checked $($inventoryRows.Count) files. Missing headers at start of check: $($changes.Count)."
