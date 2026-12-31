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
    $actual = ($items.Suite | Sort-Object -Unique) -join ','
    if ($actual -ne $Suites) { throw "Unexpected selection for $Files. Got '$actual', expected '$Suites'." }
    # A long list is split across commands on Windows. Verify the required test
    # in each suite's combined selection, without allowing an unfiltered fallback.
    if ($Pattern) {
        foreach ($suite in ($items | Group-Object Suite)) {
            if (@($suite.Group | Where-Object { !$_.Filter }).Count -or
                ($suite.Group.Filter -join '|') -notmatch $Pattern) {
                throw "Missing test filter '$Pattern' in $($suite.Name) for $Files."
            }
        }
    }
}

Assert-Selection @() ''
Assert-Selection @('README.md', 'src/InterfaceDB.Core/obj/Generated.cs', 'documentation/architecture.md') ''
Assert-Selection 'src/InterfaceDB.Core.Abstractions/Serialization/IEnvelopeIdentity.cs' 'Core,Repositories,Serialization.Protobuf,Storage.Atlas,Storage.SegmentCore,StorageMigrations,Transport,Transport.Repositories'
Assert-Selection 'InterfaceDB.Transport/TcpStoreHost.cs' 'Transport,Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/TransportContracts.cs' 'Transport,Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/EncodedStoreContracts.cs' 'Transport,Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/Records/TcpRecordProofs.cs' 'Transport,Transport.Repositories' 'RecordIdentity_|RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepository.cs' 'Transport,Transport.Repositories' 'TcpLifetime_|RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepositoryOperations.cs' 'Transport,Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/Records/TcpRecordEndpoint.cs' 'Transport,Transport.Repositories' 'TcpLifetime_|RecordAccess_'
Assert-Selection 'Idb.Libraries/Implementation/Extensions/RepositoryServiceCollectionExtensions.cs' 'Core,Repositories,StorageMigrations,Transport' 'DependencyInjection|Alias|Serializer_'
Assert-Selection 'src/InterfaceDB.Networking/NetworkManagerRegistration.cs' 'Networking,Networking.DynamicServers' 'Group|Placement'
Assert-Selection 'InterfaceDB.Transport/Repositories/RemoteEnvelopeRepository.cs' 'Transport,Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/Records/TcpRecordSession.cs' 'Transport,Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/Search/TcpQueryExecutor.cs' 'Transport' 'ServerSearch_Projected'
Assert-Selection 'InterfaceDB.Transport/Repositories/RecordIdentityBindings.cs' 'Transport,Transport.Repositories' 'RecordIdentity_|RecordAccess_'
Assert-Selection 'Idb.FilterAnalyzer/FilterIndexAnalyzer.cs' 'Analyzers' 'FilterIndexAnalyzerTests'
Assert-Selection 'Idb.Libraries/Implementation/Indexes/IndexedFilter.cs' 'Analyzers,Core,Repositories,Storage.Atlas,Storage.Blocks,Storage.SegmentCore,StorageMigrations,Transport,Transport.Repositories'
Assert-Selection 'Idb.Analyzers/OrdinalSearchAnalyzer.cs' 'Analyzers' 'OrdinalSearchAnalyzerTests'
Assert-Selection 'Idb.Libraries/Abstraction/Attributes/HashIgnoreAttribute.cs' 'Studio' 'StudioView'
Assert-Selection 'Idb.Libraries/Abstraction/Attributes/StorageScopeAttribute.cs' 'Analyzers,Core,Storage.Atlas,Storage.SegmentCore,StorageMigrations,Studio,Transport,Transport.Repositories'
Assert-Selection 'Idb.Libraries/Abstraction/Attributes/SearchIndexAttribute.cs' 'Analyzers,Core,Storage.Atlas,Storage.SegmentCore,Studio,Transport'
Assert-Selection 'Idb.Libraries/Abstraction/Attributes/EncryptedStorageFieldAttribute.cs' 'Analyzers,Core,Serialization.Protobuf,Storage.Atlas,Storage.SegmentCore,StorageMigrations,Studio,Transport,Transport.Repositories'
Assert-Selection 'Idb.Libraries/Abstraction/Attributes/StorageRelationshipAttribute.cs' 'Core,Serialization.Protobuf,Studio,Transport'
Assert-Selection 'src\InterfaceDB.Core\Indexes\SearchIndexStructures.cs' 'Core,Storage.Atlas,Storage.SegmentCore,Transport,Transport.Repositories' 'Indexed'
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
if ($mixed.Count -ne $indexPlan.Count -or ($mixed | Where-Object Suite -eq 'Core').Filter) {
    throw 'Mixed project edits must keep full test project coverage.'
}
Assert-Selection 'src/InterfaceDB.Repositories/StorageMigrations/FileStorageMigrationDestinationBinding.cs' 'StorageMigrations'
Assert-Selection 'tests/InterfaceDB.Networking.DynamicServers.Tests/PlacementTests.cs' 'Networking.DynamicServers' 'PlacementTests\.'
Assert-Selection 'InterfaceDB.Transport.Tests/DataAccessPolicyTests.cs' 'Transport,Transport.Repositories' 'TcpRepositoryTests\.DataPolicy_'
Assert-Selection 'InterfaceDb.Tests/EncryptedFieldRoundTripTests.cs' 'Core,Storage.Atlas' 'EncryptedFieldRoundTripTests\.'
Assert-Selection 'Idb.Libraries/Abstraction/Services/Repository/IRecordBatchReader.cs' 'Storage.Atlas,StorageMigrations,Transport' 'RecordBatch_'
Assert-Selection 'tests/Shared/RecordSessionContract.cs' 'Storage.Atlas,Storage.Blocks,Storage.SegmentCore'
Assert-Selection 'Idb.Libraries/Abstraction/Services/Serialization/IRecordPayloadComparer.cs' 'Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport' 'Session|ProviderCommittedRead_'
foreach ($source in 'EmbeddedRepository.Cache', 'PayloadChangeHint', 'EmbeddedRepository.Writes') {
    Assert-Selection "Idb.Libraries/Implementation/Repositories/Embedded/$source.cs" 'Core,Storage.Atlas,Storage.Blocks,Storage.SegmentCore' 'SkipUnchanged_|ProviderTests'
}
Assert-Selection 'src/InterfaceDB.Storage.Blocks/BlockStore.cs' 'Storage.Blocks,Transport'
foreach ($source in @(
    'src/InterfaceDB.Storage.Blocks/BlockStore.Snapshots.cs',
    'Idb.Libraries/Implementation/Repositories/Embedded/JournalVersions.cs',
    'InterfaceDB.Storage.SegmentCore/SegmentCore/SegmentCoreStore.Journal.cs',
    'src/InterfaceDB.Storage.Atlas/AtlasCoreStore.Journal.cs',
    'src/InterfaceDB.Storage.Blocks/OrderedTree/OrderedTreeStore.Reads.cs'
)) {
    $viewTests = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $source | Where-Object Suite -eq 'Transport')
    if (!$viewTests.Count -or ($viewTests.Filter -join '|') -notmatch 'ProviderCommittedRead_') {
        throw "Changes to $source must exercise the TCP committed-read tests."
    }
    if ($source -like '*BlockStore.Snapshots.cs' -and ($viewTests.Filter -join '|') -notmatch 'TitanCommittedRead_') {
        throw 'Changes to the Titan read view must exercise the TCP committed-read tests.'
    }
}
Assert-Selection 'experiments/BlockStorage/ComparisonModel.cs' 'Storage.Blocks'
Assert-Selection 'InterfaceDB.Transport.Tests/TestCertificates.cs' 'Networking,Studio,Transport,Transport.Repositories'
Assert-Selection 'InterfaceDB.Storage.SegmentCore/ObjectLog/ObjectLogProbeWriter.cs' 'Storage.SegmentCore,Transport' 'ObjectLogProbeTests|ConfiguredHost_MutationWalRecoversAcknowledgedBatchAfterProcessLoss'
Assert-Selection 'InterfaceDB.Storage.SegmentCore/SegmentCore/TransactionCommitJournal.cs' 'Storage.SegmentCore' 'Transaction'
Assert-Selection 'src/InterfaceDB.Storage.Atlas/AtlasConcurrentCompaction.cs' 'Storage.Atlas' 'Compaction'
Assert-Selection 'src/InterfaceDB.Storage.Abstractions/Memory/IIndexRepository.cs' 'Core,Storage.Atlas,Storage.SegmentCore,Transport,Transport.Repositories' 'Search|Indexed|Catalog'
Assert-Selection 'src/InterfaceDB.Storage.Memory/MemoryIndexRepository.cs' 'Core,Storage.Atlas,Storage.SegmentCore,Transport,Transport.Repositories' 'Search|Indexed|Catalog'
Assert-Selection 'src/InterfaceDB.Storage.Memory/ResidentStore.cs' 'Core,Storage.Atlas,Studio,Transport.Repositories' 'MemoryRepository|MemoryDeliveryHonors|Layer|LocalFirstMemory_'
Assert-Selection 'Idb.Libraries/Abstraction/Services/Serialization/IFirstKeyReader.cs' 'Core,Transport.Repositories' 'FirstKeyReadPreserves|LocalFirstMemory_'
Assert-Selection 'Idb.Libraries/Abstraction/Services/Serialization/IConditionalBatchStorage.cs' 'Core,Storage.Atlas' 'ConditionalFailureNever|MemoryDeliveryHonors'
Assert-Selection 'Idb.Libraries/Implementation/Serialization/IRepositoryAccessGuard.cs' 'Core,Transport.Repositories' 'MemoryRepository|LocalFirstMemory_'
Assert-Selection 'src/InterfaceDB.Repositories/ResilientRepository.Composition.cs' 'Repositories,Transport.Repositories' 'LocalRemote|LocalFirstMemory_'
Assert-Selection 'StorageBenchmarks.Memory/Workload.cs' ''
Assert-Selection 'StorageBenchmarks.Memory/HotCache.cs' ''
Assert-Selection 'InterfaceDb.Tests/MemoryRepositoryTests.SearchIndexRepository.cs' 'Core' 'IndexRepository_KeyedAndDefaultOwners'
Assert-Selection 'InterfaceDb.Tests/MemoryRepositoryTests.HotReads.cs' 'Core' 'ScalarCacheIsolatesExtensionBytes'
foreach ($source in 'Abstraction/Services/Repository/IRepositoryWriteQueue',
    'Implementation/Repositories/RepositoryWriteQueue', 'Implementation/Repositories/ScalarWriteSnapshotter',
    'Implementation/Extensions/RepositoryWriteQueueExtensions') {
    Assert-Selection "Idb.Libraries/$source.cs" 'Storage.Blocks,Transport,Transport.Repositories' 'WriteQueue_|Composition_SkipUnchanged'
}
foreach ($source in 'Core.Abstractions/Serialization/IScalarEnvelopeReader', 'Core.Abstractions/Serialization/IScalarEnvelopeWriter',
    'Core.Abstractions/Serialization/ScalarPropertyMap', 'Serialization.MessagePack/BinaryObjectSerializer.Scalars',
    'Serialization.MessagePack/BinaryObjectSerializer.Capture', 'Serialization.Protobuf/ProtobufObjectSerializer.Scalars') {
    Assert-Selection "src/InterfaceDB.$source.cs" 'Serialization.Protobuf,Storage.Blocks,Transport,Transport.Repositories' 'ScalarEnvelope_|SerializedIndexValues_|Serializer|Composition_SkipUnchanged'
}
$initializationSource = 'Idb.Libraries/Abstraction/Services/Serialization/IEnvelopeRepositoryInitializationStream.cs'
Assert-Selection $initializationSource 'Core,Serialization.Protobuf,Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport'
$initializerTests = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $initializationSource | Where-Object Suite -eq 'Storage.Blocks')
if (($initializerTests.Filter -join '|') -notmatch 'ScalarInitialization_') { throw 'Missing metadata-only initialization checks.' }
foreach ($source in 'ScalarReadCopies', 'ScalarSnapshotCache', 'CommittedCacheCopies') {
    Assert-Selection "Idb.Libraries/Implementation/Serialization/$source.cs" 'Core,Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Studio,Transport.Repositories' 'ScalarCache|Cache|Layer|LocalFirstMemory_'
}
Assert-Selection 'Idb.Libraries/Implementation/Serialization/SerializerRegistration.cs' 'Core,Serialization.Protobuf,Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport'
Assert-Selection 'Idb.Libraries/Implementation/Repositories/Memory/MemoryRecord.cs' 'Core,Storage.Atlas,Studio,Transport.Repositories' 'ScalarCopiesUseSeparate|MemoryDeliveryHonors|Layer|LocalFirstMemory_'
Assert-Selection 'src/InterfaceDB.Serialization.MessagePack/Binary/BinarySequence.cs' 'ConflictResolution,Core,Repositories,Serialization.Protobuf,Storage.Atlas,Storage.SegmentCore,StorageMigrations,Transport,Transport.Repositories'
Assert-Selection 'src/InterfaceDB.Serialization.MessagePack/BinaryObjectSerializer.cs' 'Core,Serialization.Protobuf,Storage.Atlas,Storage.SegmentCore,Transport' 'ScalarOptionDoesNotBypass|Revision|Serializ|Context'
Assert-Selection 'Idb.Libraries/Implementation/Serialization/EnvelopeWriteCoordinator.cs' 'Core,Storage.Atlas,Storage.Blocks,Storage.SegmentCore,StorageMigrations,Transport,Transport.Repositories' 'KeyedLookupPreserves|Revision|Rollback|Conflict|Clock|Receipt|SkipUnchanged_|Composition_SkipUnchanged'
foreach ($capability in 'IDeferredEnvelopeRevision','IDeferredEnvelopeMetadata') {
    Assert-Selection "src/InterfaceDB.Core.Abstractions/Serialization/$capability.cs" 'Core,Serialization.Protobuf,Storage.Blocks,Transport,Transport.Repositories' 'SkipUnchanged|Serializer'
}
Assert-Selection 'InterfaceDB.Transport/TransportFrameCodec.cs' 'Transport,Transport.Repositories' 'FrameCodec'
Assert-Selection 'Idb.Libraries/Implementation/Repositories/NotificationBaselineCache.cs' 'Core,Repositories,Transport,Transport.Repositories' 'Subscription|ChangePublisher'
Assert-Selection 'InterfaceDB.Transport/Repositories/RemoteEnvelopeRepository.Search.cs' 'Transport' 'TrackedSearch_'
Assert-Selection 'InterfaceDB.Transport/Repositories/RepositorySearchIndex.cs' 'Transport' 'TrackedSearch_'
Assert-Selection 'InterfaceDB.Transport/Search/TcpQueryExecutor.cs' 'Transport' 'ServerSearch_'
Assert-Selection 'InterfaceDB.Transport/Search/SegmentCoreSearchIndexStore.cs' 'Transport' 'ServerSearch_Local'
Assert-Selection 'samples/InterfaceDB.TcpStore.Host/LocalIndexHostConfiguration.cs' 'Transport' 'RecordAccess_LocalIndex|RecordAccess_HostProcess'
Assert-Selection 'InterfaceDB.Transport/Search/SearchPartition.Checkpoints.cs' 'Transport' 'ServerSearch_Local'
Assert-Selection 'Idb.Libraries/Implementation/Indexes/SearchIndexWriteBehind.cs' 'Core,Storage.Atlas,Storage.SegmentCore,Transport' 'WriteBehind|LocalCheckpoint'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepository.ServerSearch.cs' 'Transport' 'ServerSearch_'
Assert-Selection 'InterfaceDB.Transport/RepositoryLeaseProtocol.cs' 'Transport' 'Reuse_'
Assert-Selection 'InterfaceDB.Transport.Tests/TcpServerSearchTextTests.cs' 'Transport' 'ServerSearch_IndexedTextRadix'
Assert-Selection 'InterfaceDB.Transport/RepositoryLeaseProtocol.cs' 'Transport' 'ConnectionLogin_'
Assert-Selection 'InterfaceDB.Transport/RepositoryLeaseProtocol.cs' 'Transport' 'InlineRead_'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepository.ServerSearch.cs' 'Transport' 'InlineRead_'
Assert-Selection 'src/InterfaceDB.Storage.Abstractions/Transactions/IStorageTransaction.cs' 'Storage.Atlas,Storage.SegmentCore' 'StorageSession_SharedTransaction'
Assert-Selection 'src/InterfaceDB.Storage.Abstractions/Transactions/AtomicRecordBatch.cs' 'Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport,Transport.Repositories'
Assert-Selection 'src/InterfaceDB.Storage.Abstractions/Records/IJournalSession.cs' 'Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport,Transport.Repositories' 'TitanJournal|Session|Journal'
Assert-Selection 'InterfaceDB.Transport/JournaledEncodedEnvelopeStore.Changes.cs' 'Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport,Transport.Repositories'
Assert-Selection 'InterfaceDB.Transport/SegmentCoreEncodedEnvelopeStore.cs' 'Storage.SegmentCore,Transport,Transport.Repositories' 'MutationWal|AtomicBatch'
Assert-Selection 'InterfaceDB.Transport/Repositories/RemoteEnvelopeRepository.Snapshots.cs' 'Transport,Transport.Repositories' 'SnapshotDecoding_|Recovery_'
Assert-Selection 'InterfaceDB.Transport/EncodedEnvelopeSerializer.cs' 'Transport,Transport.Repositories' 'Serializer'
Assert-Selection 'InterfaceDB.Transport.Tests/InlineReadTests.cs' 'Transport' 'InlineRead_'
Assert-Selection 'InterfaceDB.Transport.Tests/TcpParallelSnapshotTests.cs' 'Transport' 'SnapshotDecoding_'
Assert-Selection 'Idb.Libraries/Implementation/Serialization/IndexedReadWindow.cs' 'Core,Serialization.Protobuf,Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport'
$readBudget = 'Idb.Libraries/Implementation/Serialization/ReadWorkerBudget.cs'
Assert-Selection $readBudget 'Core,Serialization.Protobuf,Storage.Atlas,Storage.Blocks,Storage.SegmentCore,Transport'
$budgetPlan = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths $readBudget)
if ((($budgetPlan | Where-Object Suite -eq 'Core').Filter -join '|') -notmatch 'ReadExecutionPolicyTests\.') {
    throw 'The shared worker budget must select the core execution policy tests.'
}
Assert-Selection 'InterfaceDB.Transport/TcpStoreHost.Leases.cs' 'Transport' 'Keyed_ClockAndRecord'
Assert-Selection 'InterfaceDB.Transport.Tests/ConnectionLoginTests.cs' 'Transport' 'ConnectionLogin_'
Assert-Selection 'InterfaceDB.Transport.Tests/TcpKeyedBatchTests.cs' 'Transport' 'Keyed_RefreshBatches'
Assert-Selection 'tests/InterfaceDB.Repositories.Tests/RepositoryRetryBackoffTests.cs' 'Repositories' 'FullyQualifiedName=InterfaceDB\.Development\.Tests\.Repositories\.Resilient\.RepositoryRetryBackoffTests\.'
Assert-Selection 'tests/InterfaceDB.Storage.Atlas.Tests/AtlasTelemetryTests.cs' 'Storage.Atlas' 'FullyQualifiedName=InterfaceDB\.Development\.Tests\.Storage\.Atlas\.AtlasTelemetryTests\.'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepository.KeyMigration.cs' 'Transport,Transport.Repositories' 'ScopedKeys_|ManagedKeys_'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepository.Delta.cs' 'Transport,Transport.Repositories' 'Delta_'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepository.RecordReader.cs' 'Transport,Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Transport/Repositories/ITcpAdmissionRetryPolicy.cs' 'Transport' 'BusyAdmission'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepository.Composition.cs' 'Transport,Transport.Repositories' 'CacheIdentity'
Assert-Selection 'InterfaceDB.Transport/Repositories/TcpRepositoryServiceCollectionExtensions.cs' 'Transport,Transport.Repositories' 'Serializer_'
Assert-Selection 'src/InterfaceDB.Core.Abstractions/Serialization/IStableIndexValueDecoder.cs' 'Core,Serialization.Protobuf,Transport'
Assert-Selection 'src/InterfaceDB.Serialization.MessagePack/BinaryObjectSerializer.Migrations.cs' 'Core,Storage.Atlas,Storage.SegmentCore,StorageMigrations' 'Migration'
Assert-Selection 'src/InterfaceDB.Serialization.Protobuf/ProtobufObjectSerializer.cs' 'Serialization.Protobuf,Transport'
Assert-Selection 'src/InterfaceDB.Core.Abstractions/Serialization/PooledByteBufferWriter.cs' 'Core,Transport,Transport.Repositories' 'BinarySerializer|Journal|RecordAccess_'
Assert-Selection 'Idb.Libraries/Abstraction/Services/Serialization/IFilePublication.cs' 'Core,Repositories,Storage.Atlas,Storage.SegmentCore,StorageMigrations,Transport.Repositories'
Assert-Selection 'src/InterfaceDB.Studio/StudioDiagram.razor' 'Studio' 'StudioViewTests'
Assert-Selection 'src/InterfaceDB.Networking.DynamicServers/ServerPlanner.cs' 'Networking.DynamicServers' 'PlacementTests'
Assert-Selection 'src/InterfaceDB.Networking/PublicationRouting.cs' 'Networking' 'PublicationRoutingTests'
Assert-Selection 'src/InterfaceDB.Transport.Repositories/Repositories/SynchronizedRecordAccess.cs' 'Transport.Repositories' 'RecordAccess_'
Assert-Selection 'InterfaceDB.Storage.SegmentCore/SegmentCore/PrimaryIndexMap.cs' 'Storage.SegmentCore,Transport' 'PagedIndex|ProviderCommittedRead_'
Assert-Selection 'Scripts/Get-TestMethods.ps1' 'Selection'
Assert-Selection 'Scripts/Test-Changed.ps1' 'Selection'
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
# Audit method names including linked source and container projects without running tests.
$files = @(git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard -- '*.cs')
if ($LASTEXITCODE) { throw 'Unable to list test sources.' }
$byFile = @{}
$rules = (Import-PowerShellDataFile "$PSScriptRoot/TestAreas.psd1").Areas
$subjects = @{}
foreach ($project in $catalog) {
    $directory = (Split-Path $project -Parent).Replace('\', '/') + '/'
    $suite = [IO.Path]::GetFileNameWithoutExtension($project) -replace '^InterfaceDb\.Tests$', 'Core' -replace '^(InterfaceDB|Idb)\.', '' -replace '\.Tests$', ''
    # Git still lists unstaged deletions. Audit what can be compiled now.
    # Explicit linked inputs below must still exist until the project removes them.
    $sources = @($files | Where-Object {
        $_.StartsWith($directory, [StringComparison]::OrdinalIgnoreCase) -and
            (Test-Path -LiteralPath (Join-Path $root $_) -PathType Leaf)
    })
    $xml = [xml](Get-Content -LiteralPath (Join-Path $root $project) -Raw)
    foreach ($item in $xml.SelectNodes('//Compile[@Include]')) {
        $path = [IO.Path]::GetFullPath($item.Include.Replace('\', '/'), (Join-Path $root $directory))
        $sources += [IO.Path]::GetRelativePath($root, $path).Replace('\', '/')
    }
    $subjects[$suite] = @(foreach ($file in ($sources | Sort-Object -Unique)) {
        if (!$byFile.ContainsKey($file)) {
            $byFile[$file] = @(& "$PSScriptRoot/Get-TestMethods.ps1" -File (Join-Path $root $file))
        }
        $byFile[$file]
    })
    if (!$subjects[$suite].Count) { throw "No MSTest methods found in $project." }
}
foreach ($rule in $rules) {
    foreach ($entry in $rule.Tests.GetEnumerator()) {
        if (!$subjects.ContainsKey($entry.Key)) { throw "Unknown suite $($entry.Key)." }
        foreach ($fragment in $entry.Value.Split('|')) {
            if ($fragment -ne '*' -and !($subjects[$entry.Key].Member -match [regex]::Escape($fragment))) {
                throw "TestAreas.psd1 maps $(@($rule.Paths)[0]) to an unmatched name '$fragment' in $($entry.Key)."
            }
        }
    }
}
$search = @(& "$PSScriptRoot/Get-TestPlan.ps1" -Paths 'InterfaceDB.Transport.Tests/TcpRepositorySearchTests.cs')
$actual = @($search.Filter.Split('|') | ForEach-Object { $_ -replace '^FullyQualifiedName=', '' })
$expected = $byFile['InterfaceDB.Transport.Tests/TcpRepositorySearchTests.cs'].FullName
if (Compare-Object $actual $expected -CaseSensitive) { throw 'A partial test file selected unrelated methods or missed its own methods.' }
Write-Host "Verified $($rules.Count) area rules, test namespaces and inventories ($($standard.Count) standard, $($containers.Count) container projects)."
