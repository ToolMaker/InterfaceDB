#requires -Version 7.0
# Fast routing checks, plus an inventory check that is independent of TestAreas.psd1.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$standard = @(Get-Content "$PSScriptRoot/TestProjects.json" -Raw | ConvertFrom-Json)
$containers = @(Get-Content "$PSScriptRoot/ContainerTestProjects.json" -Raw | ConvertFrom-Json)
$catalog = $standard + $containers
$projects = & git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard -- '*.csproj'
if ($LASTEXITCODE) { throw 'Failed to read the project inventory.' }
$discovered = @(foreach ($project in $projects) {
    $path = Join-Path $root $project
    if (!(Test-Path -LiteralPath $path)) { continue }
    $source = [xml](Get-Content -LiteralPath $path -Raw)
    if ($source.SelectSingleNode("//IsTestProject[text()='true']|//PackageReference[@Include='Microsoft.NET.Test.Sdk']")) {
        $project
    }
})
$missing = Compare-Object -ReferenceObject $catalog -DifferenceObject $discovered -CaseSensitive
if ($missing) { throw "Update the standard/container test inventories: $($missing.InputObject -join ', ')" }

function Assert-Selection([string[]] $Files, [string] $Suites, [string] $Pattern = '') {
    $items = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $Files -WarningAction SilentlyContinue)
    $actual = ($items.Suite | Sort-Object) -join ','
    if ($actual -ne $Suites) { throw "Unexpected selection for $Files. Got '$actual', expected '$Suites'." }
    if ($Pattern -and @($items | Where-Object { $_.Filter -notmatch $Pattern }).Count) {
        throw "Missing test filter '$Pattern' for $Files."
    }
}

Assert-Selection @() ''
Assert-Selection @('README.md', 'src/InterfaceDB.Core/obj/Generated.cs', 'documentation/architecture.md') ''
Assert-Selection 'Idb.Analyzers/OrdinalSearchAnalyzer.cs' 'Analyzers' 'OrdinalSearchAnalyzerTests'
Assert-Selection 'src\InterfaceDB.Core\Indexes\SearchIndexStructures.cs' 'Core,Storage.Atlas,Storage.SegmentCore' 'Indexed'
# Only a package-version change should narrow a test project to the index tests.
$indexProjects = @('src/InterfaceDB.Core/InterfaceDB.Core.csproj','InterfaceDb.Tests/InterfaceDb.Tests.csproj')
$prior = @{}
foreach ($project in $indexProjects) {
    $contents = (Get-Content -LiteralPath (Join-Path $root $project)) -join [char]10
    $prior[$project] = $contents -replace '(?<=<PackageReference Include="RadixForge" Version=")[^"]+', '0.0.0-test'
    if ($prior[$project] -ceq $contents) { throw "Missing RadixForge reference in $project." }
}
$indexPlan = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths 'src/InterfaceDB.Core/Indexes/SearchIndexStructures.cs')
$bump = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $indexProjects -Before $prior)
if (Compare-Object $indexPlan $bump -Property Suite,Filter) { throw 'Index package change selected the wrong tests.' }
$prior[$indexProjects[1]] = $prior[$indexProjects[1]].Replace('</PropertyGroup>', '<DefineConstants>TEST_EDIT</DefineConstants></PropertyGroup>')
$mixed = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $indexProjects -Before $prior)
if ($mixed.Count -ne 3 -or ($mixed | Where-Object Suite -eq 'Core').Filter) {
    throw 'Mixed project edits must keep full test project coverage.'
}
Assert-Selection 'src/InterfaceDB.Repositories/StorageMigrations/FileStorageMigrationDestinationBinding.cs' 'StorageMigrations'
Assert-Selection 'tests/InterfaceDB.Networking.DynamicServers.Tests/PlacementTests.cs' 'Networking.DynamicServers' 'PlacementTests\.'
Assert-Selection 'InterfaceDB.Transport.Tests/DataAccessPolicyTests.cs' 'Transport,Transport.Repositories' 'TcpRepositoryTests\.DataPolicy_'
Assert-Selection 'InterfaceDb.Tests/EncryptedFieldRoundTripTests.cs' 'Core,Storage.Atlas' 'EncryptedFieldRoundTripTests\.'
Assert-Selection 'tests/Shared/RecordSessionContract.cs' 'Storage.Atlas,Storage.SegmentCore'
Assert-Selection 'InterfaceDB.Transport.Tests/TestCertificates.cs' 'Networking,Studio,Transport,Transport.Repositories'
Assert-Selection 'InterfaceDB.Storage.SegmentCore/SegmentCore/TransactionCommitJournal.cs' 'Storage.SegmentCore' 'Transaction'
Assert-Selection 'src/InterfaceDB.Storage.Atlas/AtlasConcurrentCompaction.cs' 'Storage.Atlas' 'Compaction'
Assert-Selection 'src/InterfaceDB.Storage.Memory/ResidentStore.cs' 'Core,Studio'
Assert-Selection 'InterfaceDB.Transport/MessagePackFrameCodec.cs' 'Transport,Transport.Repositories' 'FrameCodec'
Assert-Selection 'Idb.Libraries/Implementation/Repositories/NotificationBaselineCache.cs' 'Core,Repositories,Transport,Transport.Repositories' 'Subscription'
Assert-Selection 'InterfaceDB.Authentication/Accounts/AccountContracts.cs' 'Authentication,Studio,Transport'
Assert-Selection 'Idb.Libraries/Implementation/Relationships/Relationship.cs' 'Core,Transport'
Assert-Selection 'InterfaceDb.IntegrationTests/Program.cs' 'Integration'
Assert-Selection 'Scripts/TestAreas.psd1' 'Selection'
Assert-Selection 'tests/InterfaceDB.Transport.DockerTests/DockerStoreFixture.cs' ''
Assert-Selection @('Idb.Analyzers/OrdinalSearchAnalyzer.cs', 'src/InterfaceDB.Serialization.Protobuf/EnvelopeMessage.cs',
    'Idb.Analyzers/OrdinalSearchAnalyzer.cs') 'Analyzers,Serialization.Protobuf'
$combined = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths 'Idb.Analyzers/OrdinalSearchAnalyzer.cs','Idb.Analyzers/InterfaceDbBaselineAnalyzer.cs')
if ($combined.Count -ne 1 -or $combined[0].Filter -notmatch 'OrdinalSearch' -or $combined[0].Filter -notmatch 'BaselineAnalyzer') {
    throw 'Lost one of two filters in the same project.'
}
$complete = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths 'Idb.Analyzers/OrdinalSearchAnalyzer.cs','Idb.Analyzers.Tests/Deleted.cs')
if ($complete.Count -ne 1 -or $complete[0].Filter) { throw 'A deleted test file must select the whole owning suite.' }
foreach ($path in 'global.json','Directory.Build.props','src/Unknown/NewFeature.cs') {
    $all = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $path -WarningAction SilentlyContinue)
    if ($all.Count -ne $standard.Count -or @($all | Where-Object Filter).Count) {
        throw "Expected an unfiltered standard run for $path."
    }
}
Write-Host "Selection and test inventories verified ($($standard.Count) standard, $($containers.Count) container projects)."
