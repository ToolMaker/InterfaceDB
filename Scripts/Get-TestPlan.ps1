#requires -Version 7.0
# Local selection only. The release workflow always calls the unfiltered suite runners.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Paths,
    [hashtable] $Before = @{}
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$areas = (Import-PowerShellDataFile (Join-Path $PSScriptRoot 'TestAreas.psd1')).Areas
$projects = [ordered]@{}
$links = @{}
$plan = @{}

function Get-RelativePath([string] $Base, [string] $Path) {
    $full = [IO.Path]::GetFullPath($Path.Replace('\', '/'), $Base)
    $relative = [IO.Path]::GetRelativePath($root, $full).Replace('\', '/')
    if ($relative -match '^\.\.(/|$)' -or [IO.Path]::IsPathRooted($relative)) { throw "Path outside repository: $Path" }
    return $relative
}

foreach ($project in (Get-Content (Join-Path $PSScriptRoot 'TestProjects.json') -Raw | ConvertFrom-Json)) {
    $suite = [IO.Path]::GetFileNameWithoutExtension($project) -replace '^InterfaceDb\.Tests$', 'Core' -replace '^(InterfaceDB|Idb)\.', '' -replace '\.Tests$', ''
    $projects.Add($suite, $project)
    $file = Join-Path $root $project
    $xml = [xml](Get-Content -LiteralPath $file -Raw)
    foreach ($item in $xml.SelectNodes('//Compile[@Include]')) {
        $path = Get-RelativePath (Split-Path -Parent $file) $item.Include
        $links[$path] += @($suite)
    }
}

function Add-Selection([string] $Suite, [string] $Pattern) {
    if (!$projects.Contains($Suite)) { throw "Unknown suite '$Suite' in TestAreas.psd1." }
    if ($plan[$Suite] -contains '*') { return }
    if ($Pattern -eq '*') { $plan[$Suite] = @('*'); return }
    if ($Pattern -notmatch '^[\w.]+(\|[\w.]+)*$') { throw "Invalid test pattern in $Suite." }
    $plan[$Suite] += @($Pattern.Split('|'))
}

# A partial test class can span dozens of files. Ask Roslyn which methods are in
# this one. For a missing file or a shared fixture run its whole owning suite.
function Get-TestFilePattern([string] $Path) {
    $file = Join-Path $root $Path
    if ($Path -notlike '*.cs' -or !(Test-Path -LiteralPath $file -PathType Leaf)) { return '*' }
    $text = [IO.File]::ReadAllText($file)
    if ($text -match '(?m)^\s*#if\b') { return '*' }
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($text)
    if ($tree.GetRoot().ContainsDiagnostics) { return '*' }
    $methods = foreach ($node in $tree.GetRoot().DescendantNodes()) {
        if ($node -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax]) { continue }
        if ($node.AttributeLists.Attributes.Name -match '(?:^|\.)(DataTestMethod|TestMethod)(Attribute)?$') {
            $node.Parent.Identifier.ValueText + '.' + $node.Identifier.ValueText
        }
    }
    if (!$methods) { return '*' }
    return $methods -join '|'
}

foreach ($entry in $Paths) {
    $path = Get-RelativePath $root $entry
    if ($path -match '(^|/)(\.git|bin|obj|artifacts|TestResults|\.tmp|\.codex-local|\.vs)/' -or
        $path -match '\.(md|txt|png|jpg|gif|svg|pdf|trx|nupkg|log)$') { continue }

    # Only an isolated version bump can use the index area. Keep project-wide
    # checks for changes to other dependencies, compilation or test settings.
    if ($Before.ContainsKey($path) -and
        $path -in 'src/InterfaceDB.Core/InterfaceDB.Core.csproj','InterfaceDb.Tests/InterfaceDb.Tests.csproj' -and
        (Test-Path -LiteralPath (Join-Path $root $path) -PathType Leaf)) {
        $version = [regex]'(?<=<PackageReference Include="RadixForge" Version=")[0-9A-Za-z.+-]+(?=")'
        $prior = $Before[$path]
        $current = (Get-Content -LiteralPath (Join-Path $root $path)) -join [char]10
        if ($version.Matches($prior).Count -eq 1 -and $version.Matches($current).Count -eq 1 -and
            $prior -cne $current -and $version.Replace($prior, '') -ceq $version.Replace($current, '')) {
            $path = 'src/InterfaceDB.Core/Indexes/SearchIndexStructures.cs'
        }
    }
    $owners = @($links[$path] | Where-Object { $_ })
    foreach ($suite in $projects.Keys) {
        if ($path.StartsWith((Split-Path $projects[$suite] -Parent).Replace('\', '/') + '/', [StringComparison]::OrdinalIgnoreCase)) {
            $owners += $suite
        }
    }
    if ($owners.Count) {
        $pattern = Get-TestFilePattern $path
        foreach ($suite in $owners) { Add-Selection $suite $pattern }
        continue
    }

    if ($path -match '^tests/InterfaceDB\..*\.(KeycloakTests|DockerTests)/') {
        Write-Warning "$path requires the separate container acceptance run."
        continue
    }
    if ($path -match '\.csproj$' -and (Test-Path -LiteralPath (Join-Path $root $path) -PathType Leaf) -and
        (Select-String -LiteralPath (Join-Path $root $path) -Pattern '<IsTestProject>\s*true|Microsoft\.NET\.Test\.Sdk' -Quiet)) {
        throw "Register the new test project '$path' in TestProjects.json or ContainerTestProjects.json."
    }
    if ($path -match '^InterfaceDb\.IntegrationTests/') {
        $plan['Integration'] = $true
        continue
    }
    if ($path -match '^Scripts/(TestAreas\.psd1|(Container)?TestProjects\.json|Get-TestPlan\.ps1|Test-(Changed|AllSuites|Selection|ContainerSuites)\.ps1)$|^\.github/workflows/(ci|release)\.yml$') {
        $plan['Selection'] = $true
        continue
    }

    if ($path -match '^(StorageBenchmarks(\.[^/]+)?|ContainsIndexBenchmarks|PerformanceCommon|experiments)/') {
        Write-Verbose "Use the standalone benchmark or experiment for '$path'."
        continue
    }
    # Shared build inputs can affect all projects. A module-level dependency stays with its consumers.
    if ($path -notmatch '\.(slnx?|props|targets|runsettings)$|(^|/)(global\.json|nuget\.config|packages\.lock\.json)$') {
        $rule = $areas.Where({ @($_.Paths).Where({ $path -like $_ }).Count }, 'First')
        if ($rule.Count) {
            foreach ($pair in $rule[0].Tests.GetEnumerator()) { Add-Selection $pair.Key $pair.Value }
            continue
        }
        if ($path -notmatch '\.(cs|fs|vb|razor|cshtml|resx|proto|csproj)$') { continue }
    }
    Write-Warning "Shared build input or unclassified source '$path'. Selecting all standard suites."
    foreach ($suite in $projects.Keys) { Add-Selection $suite '*' }
}

foreach ($suite in $projects.Keys) {
    if (!$plan.ContainsKey($suite)) { continue }
    $filter = ''
    if ($plan[$suite] -notcontains '*') {
        $filter = ($plan[$suite] | Sort-Object -Unique | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
        if ($filter.Length -gt 24000) { $filter = '' }
    }
    [pscustomobject]@{ Suite = $suite; Project = $projects[$suite]; Filter = $filter }
}
if ($plan.Integration) { [pscustomobject]@{ Suite = 'Integration'; Project = 'InterfaceDb.IntegrationTests'; Filter = '' } }
if ($plan.Selection) { [pscustomobject]@{ Suite = 'Selection'; Project = 'Scripts/Test-Selection.ps1'; Filter = '' } }
