# Copyright (c) 2026 Ernie Gunning. All rights reserved.
#
# Licensed under the InterfaceDB Source-Available License 1.0.
# See LICENSE in the project root for license terms.
#
# https://github.com/ToolMaker/InterfaceDB

# First matching rule wins per edited production file. Independent changes are combined.
# Keys name the projects in TestProjects.json without InterfaceDB. and .Tests.
# Match class/method names within a suite. The runner resolves exact, namespaced methods.
# A star covers the entire owning suite for genuinely shared changes.
@{
    Areas = @(
        @{ Paths = 'src/InterfaceDB.Analytics/*'; Tests = @{ Analytics = '*' } }
        @{ Paths = 'Idb.FilterAnalyzer/TrackedPropertyGenerator.cs'; Tests = @{
            Analyzers = 'TrackedPropertyGeneratorTests'
            Core = 'StoredContractChangeTrackingTests'
            'Serialization.Protobuf' = 'GeneratedTrackingSerializationTests'
        } }
        @{ Paths = 'Idb.FilterAnalyzer/IndexStartupAnalyzer.cs'; Tests = @{ Analyzers = 'StartupWarning' } }
        @{ Paths = 'Idb.FilterAnalyzer/*'; Tests = @{ Analyzers = 'FilterIndexAnalyzerTests' } }
        @{ Paths = 'documentation/examples/SourceCatalogue/*'; Tests = @{
            Core = 'QueryPageTests|StoredContractChangeTrackingTests'
            Analyzers = 'FilterIndexAnalyzerTests|TrackedPropertyGeneratorTests'
        } }
        # The transaction participant runs on the committing endpoint. Include the
        # physical ownership tests and consumers of the publication marker as well.
        @{ Paths = 'Idb.Libraries/*/Indexes/IIndexRecoveryPolicy.cs', 'Idb.Libraries/*/Indexes/IndexRecovery.cs',
            'Idb.Libraries/*/Indexes/SearchIndexManager.Recovery.cs'; Tests = @{
            Core = 'IndexRecovery_|IndexedReadWindow|RelationshipConsistencyTests|PlacedIndexTests|QueryPageTests|IndexRepository_|IndexTransaction_'
            'Storage.Blocks' = 'BlockRepositoryTests|Repository_RawTransaction'
            'Storage.SegmentCore' = 'BroadIndexed|Repository_IndexedCatalog|Repository_WriteBehind'
            'Storage.Atlas' = 'BroadIndexed|Repository_IndexedCatalog|Repository_WriteBehind'
            Transport = 'ServerSearch_|TrackedSearch_|PlacedIndex_|QueryPage_|RemoteRelationship|TwoTcpEndpoints'
            'Transport.Repositories' = 'Composition_IndexedCandidates|ComposedRelationship|CompositionSearch|QueryPage_'
        } }
        @{ Paths = 'Idb.Libraries/Implementation/Indexes/IIndexTransactionParticipant.cs',
            'Idb.Libraries/Implementation/Relationships/RelationshipPublication.cs',
            'Idb.Libraries/Implementation/Relationships/RelationshipRegistration.cs'; Tests = @{
            Analytics = 'Analytics'
            Core = 'IndexTransaction_|IndexRepository_|FileIndex_|Relationship|PlacedIndexTests|ReviewFollowup'
            'Storage.Blocks' = 'Repository_RawTransaction|TypedLocalReadsSeeTheCommitted|BlockRepositoryTests'
            'Storage.SegmentCore' = 'Repository_RawTransaction|Repository_IndexedCatalog|Repository_WriteBehind'
            'Storage.Atlas' = 'Repository_RawTransaction|Repository_IndexedCatalog|Repository_WriteBehind'
            Transport = 'RemoteRelationship|TwoTcpEndpoints|AttributedLink|PlacedIndex_|CommitCursors_'
            'Transport.Repositories' = 'ComposedRelationship|Composition_InterleavedCommit|Composition_OnlyCommittingEndpoint|Peer_OverlappingLocal'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/LocalIndexGeneration.cs'; Tests = @{
            Repositories = 'PreferredIndexTracksCommitted'
            'Transport.Repositories' = 'Composition_InterleavedCommit|Composition_OnlyCommittingEndpoint|Peer_OverlappingLocal'
        } }
        # Keep placement, recovery and query authorization ahead of the generic index rules.
        @{ Paths = 'Idb.Libraries/*/Indexes/Placement/*', 'Idb.Libraries/*/Indexes/IPlacedIndex.cs',
            'InterfaceDB.Transport/Repositories/TcpRepository.IndexPlacement.cs'; Tests = @{
            Core = 'PlacedIndexTests|CoordinatedPlacementTests|PlacementJournalTests|PlacementDeliveryTests'; Transport = 'PlacedIndex_'
        } }
        @{ Paths = 'Idb.Libraries/*/Indexes/IndexStartup.cs', 'Idb.Libraries/*/Indexes/IIndexStartupPolicy.cs'; Tests = @{
            Analyzers = 'StartupWarning'
            Core = 'PersistentSearchIndexCatalog|SearchIndexWriteBehind|PlacedIndexTests'
            'Storage.SegmentCore' = 'Repository_StartupStrategy|Repository_IndexedCatalog|Repository_WriteBehind'
            'Storage.Atlas' = 'Repository_IndexedCatalog|Repository_WriteBehind'
            Transport = 'ServerSearch_Local|PlacedIndex_'
        } }
        @{ Paths = 'Idb.Libraries/*/Indexes/QueryAccess.cs', 'Idb.Libraries/*/Indexes/IQueryAccessPolicy.cs'; Tests = @{
            Analytics = 'Analytics'
            Core = 'QueryPageTests|RelationshipQueryAccessTests|PlacedIndexTests'
            Transport = 'PropertyAccess|ServerSearch_ChecksTheAuthenticated|ServerSearch_ComposesStorePolicy|ServerSearch_ClientGate|TwoTcpEndpoints|PlacedIndex_'
            'Transport.Repositories' = 'QueryPage_|ComposedRelationship'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepository.Relationships.cs'; Tests = @{
            Transport = 'AttributedLink|RemoteRelationship|TwoTcpEndpoints'
            'Transport.Repositories' = 'ComposedRelationship'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/ResilientRepository.Relationships.cs'; Tests = @{
            'Transport.Repositories' = 'ComposedRelationship'
        } }
        # Typed query syntax, provider selection, committed views and continuations share this matrix.
        @{ Paths = 'Idb.Libraries/Abstraction/Services/Queries/*', 'Idb.Libraries/Implementation/Queries/*',
            'Idb.Libraries/*/Repository/QueryPageExtensions.cs', 'Idb.Libraries/*/Indexes/*Page*.cs',
            'Idb.Libraries/*/Indexes/*Pagination*.cs', 'Idb.Libraries/*/Indexes/*Vector*.cs',
            'Idb.Libraries/*/Indexes/*MultiIndex*.cs', 'Idb.Libraries/*/Indexes/SearchDocument.cs',
            'Idb.Libraries/*/Indexes/IndexCursors.cs', 'Idb.Libraries/*/Indexes/PositionIndexes.cs',
            'Idb.Libraries/*/Indexes/AuthorizedSearchPage.cs',
            'Idb.Libraries/*/Indexes/SearchIndexStore.Inputs.cs', 'Idb.Libraries/*/Indexes/SearchIndexStore.OrderedMatches.cs',
            'Idb.Libraries/*/Indexes/FullTextIndex.cs', 'Idb.Libraries/Implementation/Extensions/MultiIndex*.cs'; Tests = @{
            Core = 'QueryPageTests|VectorSearchTests|SearchPredicateCompilerTests|IndexedFilterTests'
            Analyzers = 'FilterIndexAnalyzerTests'
            'Serialization.Protobuf' = 'QueryPage_|HybridSearch|MultiIndexCollections|ResolvedTextIsPrepared|ProtectedResolutionBinds'
            'Storage.Blocks' = 'IndexedStoriesSurviveCommitAndRestart'
            Transport = 'QueryPage_|MultiIndexTcp|TrackedSearch_|PropertyAccess'
            'Transport.Repositories' = 'QueryPage_|CompositionSearch|ComposedRelationship'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepository.MultiIndex.cs',
            'src/InterfaceDB.Transport.Repositories/Repositories/LocalRemoteRepository.MultiIndex.cs',
            'src/InterfaceDB.Repositories/ResilientRepository.MultiIndex.cs'; Tests = @{
            Transport = 'QueryPage_|MultiIndexTcp|PropertyAccess|TwoTcpEndpoints'
            'Transport.Repositories' = 'QueryPage_|CompositionSearch|ComposedRelationship'
        } }
        @{ Paths = 'Idb.Libraries/*/Indexes/IndexedFilter.cs', 'Idb.Libraries/*/Indexes/SearchIndexMetadata.cs',
            'Idb.Libraries/*/Indexes/SearchIndexDiscovery.cs', 'Idb.Libraries/*/Indexes/SearchIndexDefinition.cs',
            'Idb.Libraries/*/Indexes/IIndexManager.cs', 'Idb.Libraries/*/Repository/IRepository.cs',
            'Idb.Libraries/*/Repository/IRepositoryReadProfile.cs'; Tests = @{
            Analyzers = 'FilterIndexAnalyzerTests|OrdinalSearchAnalyzerTests'
            Core = 'QueryPageTests|IndexedFilterTests|Search|Relationship|RepositoryNotification|MemoryRepository|EncryptedField|RepositoryTelemetryTests'
            Repositories = 'ResilientRepository|LocalRemote'
            'Storage.Blocks' = 'SerializedIndexValues_|SkipUnchanged_|BlockRepositoryTests'
            'Storage.SegmentCore' = 'Indexed|Catalog|ReviewRegression'
            'Storage.Atlas' = 'Indexed|SearchIndex'
            Transport = 'ServerSearch_|TrackedSearch_|SnapshotDecoding_'
            'Transport.Repositories' = 'Composition_|LocalFirstMemory_|ManagedModel_'
            StorageMigrations = 'Migration'
        } }
        @{ Paths = 'src/InterfaceDB.Core.Abstractions/Serialization/StoredContractChangeTracking.cs',
            'src/InterfaceDB.Core.Abstractions/Serialization/EnvelopeBindingRoute.cs',
            'src/InterfaceDB.Core.Abstractions/Serialization/EnvelopeInstance.cs',
            'src/InterfaceDB.Core.Abstractions/Serialization/IObjectChangeTracker.cs',
            'Idb.Libraries/Implementation/Repositories/Changes/*'; Tests = @{
            Core = 'StoredContractChangeTrackingTests|IsChanged_|SkipUnchanged_'
            'Serialization.Protobuf' = 'GeneratedTrackingSerializationTests'
            Analyzers = 'TrackedPropertyGeneratorTests'
            'Storage.Blocks' = 'IsChanged_|SkipUnchanged_'
            'Storage.SegmentCore' = 'IsChanged_'
            'Storage.Atlas' = 'IsChanged_'
            StorageMigrations = 'IsChanged_'
            Transport = 'SkipUnchanged_'
            'Transport.Repositories' = 'Composition_SkipUnchanged|IsChanged_|Version_ComposedCacheMigrates'
        } }
        @{ Paths = 'src/InterfaceDB.Core.Abstractions/Serialization/IDeferredEnvelopeRevision.cs',
            'src/InterfaceDB.Core.Abstractions/Serialization/IDeferredEnvelopeMetadata.cs'; Tests = @{
            Core = 'SkipUnchanged_|RevisionWriteTests'
            'Storage.Blocks' = 'SkipUnchanged_|SerializedIndexValues_|WriteQueue_'
            Transport = 'SkipUnchanged_|ScalarEnvelope_|BatchMutationReads_|DeferredMetadata_'
            'Transport.Repositories' = 'Composition_SkipUnchanged'
            'Serialization.Protobuf' = 'Serializer'
        } }
        @{ Paths = 'src/InterfaceDB.Core.Abstractions/Serialization/IScalarEnvelope*.cs',
            'src/InterfaceDB.Core.Abstractions/Serialization/ScalarPropertyMap.cs',
            'src/InterfaceDB.Serialization.MessagePack/BinaryObjectSerializer.Scalars.cs',
            'src/InterfaceDB.Serialization.MessagePack/BinaryObjectSerializer.Capture.cs',
            'src/InterfaceDB.Serialization.Protobuf/ProtobufObjectSerializer.Scalars.cs'; Tests = @{
            'Storage.Blocks' = 'SkipUnchanged_|SerializedIndexValues_|WriteQueue_|ScalarCache|ScalarInitialization_'
            Transport = 'SkipUnchanged_|ScalarEnvelope_|PublishedSearch_|WriteQueue_|DeferredMetadata_'
            'Transport.Repositories' = 'Composition_SkipUnchanged'
            'Serialization.Protobuf' = 'Serializer'
        } }
        @{ Paths = 'Idb.Libraries/*/*RepositoryWriteQueue*.cs',
            'Idb.Libraries/Implementation/Repositories/ScalarWriteSnapshotter.cs'; Tests = @{
            'Storage.Blocks' = 'WriteQueue_'; Transport = 'WriteQueue_'; 'Transport.Repositories' = 'Composition_SkipUnchanged'
        } }
        @{ Paths = 'Idb.Libraries/Abstraction/Services/Repository/IRecordBatchReader.cs',
            'Idb.Libraries/Implementation/Repositories/RecordIdBatch.cs'; Tests = @{
            Core = 'PropertyAccess'
            'Storage.Atlas' = 'RecordBatch_'; Transport = 'RecordBatch_'; StorageMigrations = 'RecordBatch_'
        } }
        @{ Paths = 'Idb.Libraries/Abstraction/Services/Serialization/IRecordPayloadComparer.cs'; Tests = @{
            'Storage.SegmentCore' = 'Session|SkipUnchanged_'; 'Storage.Atlas' = 'Session|SkipUnchanged_'
            'Storage.Blocks' = 'StorageSession_|SkipUnchanged_|TitanJournal|OrderedTree'
            Transport = 'ProviderCommittedRead_|TitanCommittedRead_|DurableJournal_'
        } }
        @{ Paths = 'Idb.Libraries/Abstraction/Services/Serialization/IJournalRecordSession.cs',
            'Idb.Libraries/Implementation/Repositories/Embedded/WindowedJournal.cs',
            'Idb.Libraries/Implementation/Repositories/Embedded/Journal*.cs'; Tests = @{
            'Storage.SegmentCore' = 'Session|Primary|CommitJournalFlushFailure'
            'Storage.Atlas' = 'Session|Hybrid|JournalFlush'
            'Storage.Blocks' = 'TitanJournal|OrderedTree'
            Transport = 'Journal|ProviderCommittedRead_|TitanCommittedRead_|DurableBatch_|SharedSearch_PhaseTrace'
            'Transport.Repositories' = 'Journal|Partition|Cursor|Recovery'
        } }
        # The embedded metadata cache also participates in save decisions.
        # Match it before the generic cache rule and after the journal rules.
        @{ Paths = 'Idb.Libraries/Implementation/Repositories/Embedded/*'; Tests = @{
            Core = 'Cache|File|Review|Retained|Revision|Notification|Security|SkipUnchanged_'
            'Storage.Blocks' = 'SkipUnchanged_|BlockRepositoryTests|ScalarCache|Repository_RawTransaction'
            'Storage.SegmentCore' = 'ProviderTests|Cache'; 'Storage.Atlas' = 'ProviderTests|Cache'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Blocks/*'; Tests = @{
            'Storage.Blocks' = '*'; Transport = 'TitanCommittedRead_|ProviderCommittedRead_|DurableJournal_|DurableBatch_'
        } }
        @{ Paths = 'Idb.Analyzers/OrdinalSearchAnalyzer.cs'; Tests = @{ Analyzers = 'OrdinalSearchAnalyzerTests' } }
        @{ Paths = 'Idb.Analyzers/InterfaceDbBaselineAnalyzer.cs'; Tests = @{ Analyzers = 'InterfaceDbBaselineAnalyzerTests' } }
        @{ Paths = 'Idb.Analyzers/*'; Tests = @{ Analyzers = '*' } }

        # Changes to record identity cross the storage, application and protected TCP boundaries.
        @{ Paths = 'src/InterfaceDB.Core.Abstractions/Serialization/IEnvelopeIdentity.cs', 'src/InterfaceDB.Core.Abstractions/Serialization/IObjectEnvelope.cs',
            'Idb.Libraries/*/IEnvelopeStorageIdentityFactory.cs', 'Idb.Libraries/*/FileObjectEnvelope.cs'; Tests = @{
            Core = 'Envelope|StorageIdentity|Serializ|Context|Retained|Revision|Metadata|Review|CacheIsolation|MemoryRepository'
            'Serialization.Protobuf' = 'Serializer'
            'Storage.SegmentCore' = 'ProviderTests|Revision|Migration|Context|Cache'
            'Storage.Atlas' = 'ProviderTests|Revision|Migration|Context|Cache'
            Repositories = 'ResilientRepository|Metadata|Conflict|RealProvider'
            StorageMigrations = 'EncryptedField|StorageMigrationTests'
            Transport = 'RecordIdentity_|RecordAccess_|TcpRecordProjectionBuffer|Keyed_|ContextBound|ServerSearch_Projected'
            'Transport.Repositories' = 'RecordAccess_|Composition_|Recovery_|Delta_|ManagedKeys_'
        } }
        # Attribute discovery also affects the analyzer and Studio consumers.
        @{ Paths = 'Idb.Libraries/*/HashIgnoreAttribute.cs'; Tests = @{ Studio = 'StudioAccess|StudioView' } }
        @{ Paths = 'Idb.Libraries/*/StorageScopeAttribute.cs'; Tests = @{
            Analyzers = 'InterfaceDbBaselineAnalyzerTests'
            Core = 'Scope|Migration|Relationship|MemoryRepository|FileName|StorageIdentity|Registration'
            'Storage.SegmentCore' = 'Scope|Registration|Migration'
            'Storage.Atlas' = 'Registration|Migration|StorageIdentity'
            StorageMigrations = 'Version|Alias|Registration|Factory'
            Transport = 'Schema|Scope|Registration'; 'Transport.Repositories' = 'Schema|Registration|Version'
            Studio = 'StudioAccess|StudioView'
        } }
        @{ Paths = 'Idb.Libraries/*/SearchIndexAttribute.cs', 'Idb.Libraries/*/NotSearchIndexedAttribute.cs'; Tests = @{
            Analyzers = 'OrdinalSearchAnalyzerTests|FilterIndexAnalyzerTests'
            Core = 'Search|Indexed|ReviewFollowup|ReviewRegression|MemoryRepository|RelationshipQuery|Radix'
            'Storage.SegmentCore' = 'Indexed|Catalog'; 'Storage.Atlas' = 'Indexed|SearchIndex'
            Transport = 'TrackedSearch_|ServerSearch_'; Studio = 'StudioAccess|StudioView'
        } }
        @{ Paths = 'Idb.Libraries/*/EncryptedStorageFieldAttribute.cs', 'Idb.Libraries/*/EncryptedStorageAttribute.cs'; Tests = @{
            Analyzers = 'OrdinalSearchAnalyzerTests|FilterIndexAnalyzerTests'
            Core = 'Encrypt|Context|Rollback|Security|Indexed|Search'
            'Storage.SegmentCore' = 'Encrypt|Rollback|Context'; 'Storage.Atlas' = 'Encrypt|Security|Rollback|Context'
            Transport = 'Encrypt|Context|ScopedKeys_|TrackedSearch_|ServerSearch_ClientEncrypted|ContractPolicy'
            'Transport.Repositories' = 'Encrypt|Context|ContractPolicy'; 'Serialization.Protobuf' = 'Encrypt|Context'
            StorageMigrations = 'Encrypt'; Studio = 'StudioAccess|StudioView'
        } }
        @{ Paths = 'Idb.Libraries/*/StorageRelationshipAttribute.cs'; Tests = @{
            Core = 'Relationship'; Transport = 'AttributedLink'; 'Serialization.Protobuf' = 'AttributedLink'
            Studio = 'StudioAccess|StudioView'
        } }
        @{ Paths = 'Idb.Libraries/*/SearchIndexStore.Relationships.cs'; Tests = @{ Core = 'Search|Indexed|Relationship' } }
        @{ Paths = 'samples/InterfaceDB.Relationships/*'; Tests = @{ Core = 'Relationship' } }
        @{ Paths = 'samples/InterfaceDB.LocalRemote.Client/*'; Tests = @{ Repositories = '*'; 'Transport.Repositories' = 'Composition_|Peer' } }
        @{ Paths = 'Idb.Libraries/Implementation/Extensions/RepositoryServiceCollectionExtensions.cs'; Tests = @{
            Core = 'DependencyInjection|FileEnvelopeRepository|Migration|Retained|Registration|MemoryRepository|Relationship|CommittedScalarCache'
            StorageMigrations = 'Alias|Registration|Factory'; Repositories = 'RealProvider|Composition|DependencyInjection'
            Transport = 'Serializer_|AttributedLink'
        } }
        @{ Paths = 'Idb.Libraries/Implementation/Migrations/FileSystemMigrationStrategyBase.cs'; Tests = @{
            Core = 'Migration|RevisionCompatibility'; StorageMigrations = 'Revision|Receipt|FileToSegment'
        } }
        @{ Paths = 'src/InterfaceDB.Networking/NetworkManagerRegistration.cs'; Tests = @{
            Networking = 'Group|Route'; 'Networking.DynamicServers' = 'Placement|Monitoring'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepository.cs', 'InterfaceDB.Transport/Repositories/TcpRepositoryOperations.cs'; Tests = @{
            Transport = 'RecordAccess_|RecordIdentity_|Keyed_|BatchMutationReads_|Serializer_|RoutingIsOptional|Reuse_|InlineRead_|ConnectionLogin_|ScopedKeys_|ServerSearch_|TrackedSearch_|SnapshotDecoding_|Delta_|AccountSwitch|IndependentClientsRefreshIndexes|ConflictReadCurrent|BusyAdmission|TcpLifetime_|CommitCursors_'
            'Transport.Repositories' = 'RecordAccess_|Composition_|Recovery_|Delta_|Scope|Conflict'
        } }
        @{ Paths = 'samples/InterfaceDB.TcpRepository.Client/*', 'samples/InterfaceDB.TcpStore.Client/*'; Tests = @{ Transport = 'HostProcess|Record|Profile' } }
        @{ Paths = 'MigrationTool/*'; Tests = @{ Core = 'Migration'; StorageMigrations = '*' } }
        @{ Paths = 'IdbDemoStorage/*', 'InterfaceDb.ConsoleApp/*'; Tests = @{ Core = 'File|Migration|Relationship' } }
        @{ Paths = 'Idb.Libraries/*/Indexes/SearchIndexWriteBehind.cs'; Tests = @{
            Core = 'SearchIndexWriteBehind|PersistentSearchIndexCatalog'
            'Storage.SegmentCore' = 'Indexed|Catalog|Repository_WriteBehind|Repository_MemoryOnly_IgnoresBackground'
            'Storage.Atlas' = 'Indexed|Catalog|Repository_WriteBehind|Repository_MemoryOnly_IgnoresBackground'
            Transport = 'ServerSearch_Local'
        } }
        @{ Paths = 'src/InterfaceDB.Core*/Indexes/*', 'Idb.Libraries/*/Indexes/*', 'Idb.Libraries/*/*SearchIndex*',
                   'src/InterfaceDB.Storage.Abstractions/Memory/IIndexRepository.cs', 'src/InterfaceDB.Storage.Memory/MemoryIndexRepository.cs'; Tests = @{
            Analytics = 'Analytics'
            Core = 'QueryPageTests|Search|Indexed|IndexStatisticsTests|ReviewFollowup|ReviewRegression|MemoryRepository|RelationshipQuery|Radix'
            'Storage.SegmentCore' = 'Indexed|Catalog|Repository_WriteBehind|Repository_MemoryOnly_IgnoresBackground|Repository_StartupStrategy'
            'Storage.Atlas' = 'Indexed|Catalog|SearchIndex|Repository_WriteBehind|Repository_MemoryOnly_IgnoresBackground'
            Transport = 'ServerSearch_Local|ServerSearch_IndexedTextRadix|ServerSearch_Pages|ServerSearch_ProjectedEvicts|ServerSearch_SharedProjection|TrackedSearch_|SnapshotDecoding_|PublishedSearch_HostAndClientUseIndependentStatistics'
            'Transport.Repositories' = 'Composition_IndexedCandidates'
        } }
        @{ Paths = 'src/InterfaceDB.Core/Reads/*'; Tests = @{
            Core = 'OrderedRead|IndexedRead|FileSubtypeBatch'
            'Storage.SegmentCore' = 'Indexed|Scan'
            'Storage.Atlas' = 'Indexed|Scan'
        } }
        @{ Paths = 'src/InterfaceDB.Core/Revisions/*'; Tests = @{
            Core = 'Revision|Rollback|Locking'
            'Storage.SegmentCore' = 'Revision|Rollback'
            'Storage.Atlas' = 'Revision|Rollback'
            Transport = 'Revision'
        } }
        @{ Paths = 'Idb.Libraries/*/*Relationship*'; Tests = @{
            Core = 'Relationship|PlacedIndexTests'
            Transport = 'AttributedLink|RemoteRelationship|TwoTcpEndpoints|PlacedIndex_'
            'Transport.Repositories' = 'ComposedRelationship'
        } }
        @{ Paths = 'Idb.Libraries/*/StorageAccess*Attribute.cs'; Tests = @{
            Transport = 'DataPolicy_|ContractPolicy|StorageAccess_'
            'Transport.Repositories' = 'ContractPolicy|InterfaceScopes|UserScopedCache'
            Studio = 'StudioAccess|StudioTransport'
        } }
        @{ Paths = 'Idb.Libraries/*/SearchQueryPlanExplanation.cs'; Tests = @{
            Core = 'Search|Indexed|ReviewRegression|Radix|RelationshipQuery'
            Transport = 'TrackedSearch_'
        } }
        @{ Paths = 'Idb.Libraries/*/MemoryWriteMode.cs', 'Idb.Libraries/*/MemoryPersistenceException.cs', 'Idb.Libraries/*/IMemoryRepositoryControl.cs'; Tests = @{
            Core = 'MemoryRepository'
            Studio = 'Layer|Diagram'
        } }
        @{ Paths = 'Idb.Libraries/*/IReportSource.cs', 'Idb.Libraries/*/IReportObjectReader.cs'; Tests = @{
            Core = 'MemoryRepository|Report'
            Studio = 'Report|Layer'
        } }
        @{ Paths = 'Idb.Libraries/*/RepositoryDelta.cs', 'Idb.Libraries/*/RepositoryRefreshGuard.cs', 'Idb.Libraries/*/RepositoryEndpointUnavailableException.cs'; Tests = @{
            Transport = 'Delta_|Offline|Unavailable'
            Repositories = 'Synchronize|Invalidat|Recoverable|Preferred'
            'Transport.Repositories' = 'Delta_|Recovery_|Composition_|Loop_'
        } }
        @{ Paths = 'Idb.Libraries/*/IEnvelopeImportRepository.cs', 'Idb.Libraries/*/IRepositoryDataAvailability.cs'; Tests = @{
            Core = 'Migration|Transfer'
            StorageMigrations = '*'
            'Storage.SegmentCore' = 'Migration|Transfer'
            'Storage.Atlas' = 'Migration|Transfer'
        } }
        @{ Paths = 'Idb.Libraries/*/IRevisionEditingRepository.cs', 'Idb.Libraries/*/RetainedVersionOptions.cs'; Tests = @{
            Core = 'Retained|Revision'
            'Storage.SegmentCore' = 'Retained|Revision'
            'Storage.Atlas' = 'Retention|Revision'
            StorageMigrations = 'Retained'
        } }
        @{ Paths = 'Idb.Libraries/*/Reporting/*'; Tests = @{ Core = 'MemoryRepository'; Studio = 'Report|Layer'; Analytics = '*' } }
        # These capabilities live next to the serializer contracts but affect only memory operations.
        @{ Paths = 'Idb.Libraries/*/Serialization/IRepositoryAccessGuard.cs'; Tests = @{
            Core = 'MemoryRepository'; 'Transport.Repositories' = 'LocalFirstMemory_'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/IFirstKeyReader.cs'; Tests = @{
            Core = 'FirstKeyReadPreserves'; 'Transport.Repositories' = 'LocalFirstMemory_'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/IConditionalBatchStorage.cs'; Tests = @{
            Core = 'EncryptedBatchKeeps|BoundedDeliveryPreserves|ConditionalFailureNever|FlushOnlyWaits'
            'Storage.Atlas' = 'MemoryDeliveryHonors'
        } }
        @{ Paths = 'Idb.Libraries/*/Memory/*', 'Idb.Libraries/*/MemoryRepository*', 'src/InterfaceDB.Storage.Memory/*', 'src/InterfaceDB.Storage.Abstractions/Memory/*'; Tests = @{
            Core = 'MemoryRepository'; Studio = 'Layer'
            'Storage.Atlas' = 'MemoryDeliveryHonors'; 'Transport.Repositories' = 'LocalFirstMemory_'
        } }
        @{ Paths = 'Idb.Libraries/*/Maintenance/*Notification*', 'Idb.Libraries/*/MaintenanceNotification*'; Tests = @{
            Core = 'Maintenance|Compaction'; 'Storage.SegmentCore' = 'Maintenance|Compaction'; 'Storage.Atlas' = 'Maintenance|Compaction'
        } }
        @{ Paths = 'Idb.Libraries/*/*Notification*', 'Idb.Libraries/*/*PubSub*'; Tests = @{
            Core = 'Notification|ChangeSource|Subscription|MemoryRepository'
            Repositories = 'Subscribers|ChangePublisher'
            Transport = 'Push_|Subscription|Notification'
            'Transport.Repositories' = 'Push_|Subscription|Notification'
        } }
        # The copy policy is shared by Memory and the committed caches. Keep this
        # ahead of the generic cache and serializer rules.
        @{ Paths = 'Idb.Libraries/Implementation/Serialization/ScalarReadCopies.cs',
            'Idb.Libraries/Implementation/Serialization/ScalarSnapshotCache.cs',
            'Idb.Libraries/Implementation/Serialization/CommittedCacheCopies.cs'; Tests = @{
            Core = 'Cache|MemoryRepository|Retained'; Studio = 'Layer'
            'Storage.SegmentCore' = 'Cache'; 'Storage.Atlas' = 'Cache|MemoryDeliveryHonors'
            'Storage.Blocks' = 'ScalarCache'; 'Transport.Repositories' = 'LocalFirstMemory_'
        } }
        @{ Paths = 'Idb.Libraries/*/Cache/*', 'Idb.Libraries/*/*Cache*'; Tests = @{
            Core = 'Cache|MemoryRepository|Retained'
            'Storage.SegmentCore' = 'Cache'; 'Storage.Atlas' = 'Cache'
        } }
        @{ Paths = 'Idb.Libraries/*/*Encrypt*', 'Idb.Libraries/*/*Rollback*'; Tests = @{
            Core = 'Encrypt|Context|Rollback|Security'
            'Storage.SegmentCore' = 'Encrypt|Rollback|Context'
            'Storage.Atlas' = 'Encrypt|Security|Rollback|Context'
            Transport = 'Encrypt|Context|ScopedKeys_'; StorageMigrations = 'Encrypt'
        } }
        @{ Paths = 'src/InterfaceDB.Core.Abstractions/Serialization/IStableIndexValueDecoder.cs'; Tests = @{
            Transport = 'TrackedSearch_|ServerSearch_|SerializerPasses_|IndependentClientsRefreshIndexes'
            'Serialization.Protobuf' = '*'
            Core = 'BinarySerializer|IndexedRead'
        } }
        @{ Paths = 'src/InterfaceDB.Serialization.MessagePack/BinaryObjectSerializer.Migrations.cs'; Tests = @{
            Core = 'Migration|RevisionCompatibility'; StorageMigrations = 'Migration'
            'Storage.SegmentCore' = 'Migration'; 'Storage.Atlas' = 'Migration'
        } }
        @{ Paths = 'src/InterfaceDB.Serialization.MessagePack/BinaryObjectSerializer.cs'; Tests = @{
            Core = 'BinarySerializer|BinaryObjectSerializer|ContextualObjectSerializer|Migration|RevisionCompatibility|Security|ScalarCop|ScalarReuse|ScalarCache|ScalarOption|ConcurrentScalar|ScalarNotifications'
            Transport = 'Serializer|FrameCodec|Revision'
            'Storage.SegmentCore' = 'Serializ|Context|Migration'; 'Storage.Atlas' = 'Serializ|Context|Migration'
            'Serialization.Protobuf' = 'Revision|RepositoryReopen|WrongFormat|EncryptionRotation'
        } }
        @{ Paths = 'src/InterfaceDB.Core.Abstractions/Serialization/PooledByteBufferWriter.cs'; Tests = @{
            Core = 'BinarySerializer|BinaryObjectSerializer|ContextualObjectSerializer|Security'
            Transport = 'Record|Serializer|FrameCodec|Journal|Revision'
            'Transport.Repositories' = 'RecordAccess_|Journal|PeerFrame'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/*File*Publication.cs', 'src/InterfaceDB.Storage.File/*Publication*.cs', 'src/InterfaceDB.Storage.File/FilePublisher.cs'; Tests = @{
            Core = 'File|Directory|Locking|Rollback|Review|Revision|Transfer'
            StorageMigrations = '*'
            Repositories = 'File|RealProvider'
            'Transport.Repositories' = 'Regression_PeerReopen|Regression_JournalRetry|Regression_RegistrationRetry'
            'Storage.SegmentCore' = 'Durable|Flush|Transfer|Directory|Journal|Independent'
            'Storage.Atlas' = 'Reopen|Transfer|Recovery'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/*EnvelopeStorageChange*'; Tests = @{
            Core = 'Notification|ChangeSource|Subscription|MemoryRepository|FileEnvelopeRepository'
            Repositories = 'ChangePublisher|RealProvider'
            Transport = 'Subscription|Notification|Push_'
            'Transport.Repositories' = 'Subscription|Notification|Push_'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/*Retained*', 'Idb.Libraries/*/Serialization/FileRetention*'; Tests = @{
            Core = 'Retained|Revision|Compaction'
            'Storage.SegmentCore' = 'Retained|Revision|Compaction'
            'Storage.Atlas' = 'Retention|Revision|Compaction'
            StorageMigrations = 'Retained'
        } }
        @{ Paths = 'Idb.Libraries/Abstraction/Services/Serialization/IEnvelopeRepositoryInitializationStream.cs',
            'Idb.Libraries/Implementation/Serialization/StorageObjectCachePolicy.cs'; Tests = @{
            Core = 'Cache|Serializ|Envelope|Encrypt|Context|TransferBoundary|Security'
            'Serialization.Protobuf' = '*'; Transport = 'Serializ|FrameCodec|RoundTrip'
            'Storage.SegmentCore' = 'Serializ|Context|Indexed|Catalog|Cache'
            'Storage.Atlas' = 'Serializ|Context|Indexed|Catalog|Cache'
            'Storage.Blocks' = 'ScalarInitialization_|ScalarCache|SerializedIndexValues_'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/IndexedReadWindow.cs', 'Idb.Libraries/*/Serialization/EnvelopeBatchReader.cs', 'Idb.Libraries/*/Serialization/EnvelopeBatchEnumeration.cs',
            'Idb.Libraries/*/Serialization/ReadWorkerBudget.cs', 'Idb.Libraries/*/Serialization/*ReadExecutionPolicy.cs', 'InterfaceDB.Transport/OrderedDecodeWindow.cs'; Tests = @{
            Core = 'OrderedRead|IndexedRead|IndexedCandidate|ReadExecutionPolicy|FileSubtypeBatch|BinarySerializerScan|ReviewFollowup|IndexRecovery_|RelationshipConsistencyTests'
            'Storage.SegmentCore' = 'BroadIndexed|Scan|Window'
            'Storage.Atlas' = 'BroadIndexed|Scan'
            'Storage.Blocks' = '*'
            'Serialization.Protobuf' = 'BatchedSerializer'; Transport = 'SnapshotDecoding_|ServerSearch_BoundedBuild'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/*File*', 'Idb.Libraries/*/Serialization/IStorageWriteLock.cs'; Tests = @{
            Core = 'File|Directory|Locking|Rollback|Transfer|CachedEnvelope|Review|Revision|Security|Retained|SkipUnchanged_'
            StorageMigrations = 'Source|Receipt|Publication|Retirement|Cleanup|FileToSegment'
            Repositories = 'File|RealProvider'
            'Storage.SegmentCore' = 'Durable|Flush|Transfer|Directory'
            'Storage.Atlas' = 'Reopen|Transfer|Recovery'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/*RevisionTimestampGenerator.cs', 'Idb.Libraries/*/Serialization/StoreRevisionClock.cs', 'Idb.Libraries/*/Serialization/IRevisionFloor.cs', 'Idb.Libraries/*/Serialization/*ConflictStrategy.cs', 'Idb.Libraries/*/Serialization/StrictTimestampMatchStrategy.cs', 'Idb.Libraries/*/Serialization/EnvelopeWriteCoordinator.cs'; Tests = @{
            Core = 'Revision|Rollback|Conflict|Locking|Security|KeyedLookupPreserves|ScalarCacheIsolates|SkipUnchanged_'
            'Storage.Blocks' = 'SkipUnchanged_|Revision|WriteQueue_'
            'Storage.SegmentCore' = 'Revision|Rollback|Concurrent'
            'Storage.Atlas' = 'Revision|Rollback|Conflict'
            Transport = 'Revision|Conflict|Clock|SkipUnchanged_|DeferredMetadata_'
            'Transport.Repositories' = 'Composition_SkipUnchanged'
            StorageMigrations = 'Revision|Clock|Receipt'
        } }
        @{ Paths = 'Idb.Libraries/Implementation/Serialization/SerializerRegistration.cs'; Tests = @{
            Core = 'Serializ|Envelope|Encrypt|Context|TransferBoundary|Security|MemoryRepository|CommittedScalarCache'
            'Serialization.Protobuf' = '*'; Transport = 'Serializ|FrameCodec|RoundTrip'
            'Storage.SegmentCore' = 'Serializ|Context|Cache'; 'Storage.Atlas' = 'Serializ|Context|ScalarCache'
            'Storage.Blocks' = 'ScalarCache'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/*'; Tests = @{
            Core = 'Serializ|Envelope|Encrypt|Context|TransferBoundary|Security'
            'Serialization.Protobuf' = '*'; Transport = 'Serializ|FrameCodec|RoundTrip'
            'Storage.SegmentCore' = 'Serializ|Context'; 'Storage.Atlas' = 'Serializ|Context'
        } }
        @{ Paths = 'Idb.Libraries/*/Migrations/*', 'Idb.Libraries/*/*Migration*Exception.cs', 'Idb.Libraries/*/MigrationStrategyType.cs'; Tests = @{
            Core = 'Migration|RevisionCompatibility'; StorageMigrations = '*'
            'Storage.SegmentCore' = 'Migration'; 'Storage.Atlas' = 'Migration'
        } }
        @{ Paths = 'Idb.Libraries/*/Maintenance/*', 'Idb.Libraries/*/*Compaction*', 'Idb.Libraries/*/MaintenanceBudgetOptions.cs'; Tests = @{
            Core = 'Compaction'; 'Storage.SegmentCore' = 'Maintenance|Compaction'; 'Storage.Atlas' = 'Maintenance|Compaction'
        } }
        @{ Paths = 'Idb.Libraries/Diagnostics/*'; Tests = @{
            Core = 'Telemetry'; Transport = 'Telemetry'; 'Storage.Atlas' = 'Telemetry'; 'Storage.SegmentCore' = 'Diagnostics'
        } }
        @{ Paths = 'Idb.Libraries/*/Networking/*', 'Idb.Libraries/*/NetworkManager*'; Tests = @{ Networking = '*' } }
        @{ Paths = 'Idb.Libraries/*/InMemory*EnvelopeKeyFactory*', 'Idb.Libraries/*/FlatFileStorageIdentityFactory*', 'Idb.Libraries/*/StringExtensions.cs'; Tests = @{ Core = 'StorageIdentity|Factory|Envelope|Revision' } }
        @{ Paths = 'src/InterfaceDB.Storage.File/CommitSelection.cs', 'src/InterfaceDB.Storage.File/DurableFileSystem*.cs',
            'src/InterfaceDB.Storage.Abstractions/Files/CommitMethod.cs', 'src/InterfaceDB.Storage.Abstractions/Files/IDurableFileSystem.cs',
            'src/InterfaceDB.Storage.Abstractions/Files/StorageWriteOptions.cs', 'src/InterfaceDB.Storage.Abstractions/Files/IDirectFileWriter.cs',
            'src/InterfaceDB.Storage.File/*CommitOutput.cs', 'src/InterfaceDB.Storage.File/PreparedJournal.cs',
            'Idb.Libraries/Abstraction/Options/StoragePolicy.cs', 'Scripts/CommitProbe.cs'; Tests = @{
            Core = 'StorageReviewHardeningTests|File|Directory|Locking|Rollback|Transfer|Revision'
            StorageMigrations = '*'; Repositories = 'File|RealProvider'
            'Storage.SegmentCore' = 'Durable|Flush|Transfer|Reopen'
            'Storage.Atlas' = 'Flush|Reopen|Transfer'
            'Storage.Blocks' = '*'
            Transport = 'CommitBarrierTests|WriteOptions_|DurableJournal_|SegmentedChangeJournalTests'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.File/Segments/*'; Tests = @{ 'Storage.SegmentCore' = 'SegmentCoreStore|ObjectLog'; 'Storage.Atlas' = 'Hybrid|Recovery' } }
        @{ Paths = 'src/InterfaceDB.Storage.File/Transfers/*'; Tests = @{
            Core = 'Transfer|Rollback'; StorageMigrations = '*'
            'Storage.SegmentCore' = 'Backup|Restore'; 'Storage.Atlas' = 'Backup|Restore'
        } }
        @{ Paths = 'Idb.Libraries/*/FileEnvelope*', 'Idb.Libraries/*/*FileName*', 'src/InterfaceDB.Storage.File/*', 'src/InterfaceDB.Storage.Abstractions/Files/*'; Tests = @{
            Core = 'File|Directory|Locking|Rollback|Transfer|CachedEnvelope|Review|Revision'
            StorageMigrations = '*'; Repositories = 'File|RealProvider'
            'Storage.SegmentCore' = 'Durable|Flush|Transfer'; 'Storage.Atlas' = 'Reopen|Transfer'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Abstractions/Transactions/IStorageTransaction.cs'; Tests = @{
            'Storage.SegmentCore' = 'Transaction|StorageSession|Compatibility'; 'Storage.Atlas' = 'Transaction|StorageSession'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Abstractions/Transactions/AtomicRecordBatch.cs'; Tests = @{
            'Storage.SegmentCore' = 'Batch|Transaction|StorageSession'; 'Storage.Atlas' = 'Batch|Transaction|StorageSession'
            'Storage.Blocks' = '*'; Transport = 'Batch|Journal|ProviderCommittedRead_|TitanCommittedRead_'
            'Transport.Repositories' = 'Batch|Journal|Recovery'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Abstractions/Records/IJournalSession.cs'; Tests = @{
            'Storage.SegmentCore' = 'Session|MutationWal|CommitJournalFlushFailure'; 'Storage.Atlas' = 'Session'
            'Storage.Blocks' = 'TitanJournal'; Transport = 'SegmentCoreEncodedStore|Journal|Partition|AtomicBatch|BulkWindows|ProviderCommittedRead_|TitanCommittedRead_'
            'Transport.Repositories' = 'Journal|Partition|Cursor|Recovery'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Abstractions/Records/*'; Tests = @{
            'Storage.SegmentCore' = 'Session'; 'Storage.Atlas' = 'Session'
        } }
        @{ Paths = 'src/InterfaceDB.Core.Abstractions/Serialization/*', 'src/InterfaceDB.Serialization.MessagePack/*'; Tests = @{
            Core = '*'; 'Serialization.Protobuf' = '*'; 'Storage.SegmentCore' = '*'; 'Storage.Atlas' = '*'
            Transport = '*'; 'Transport.Repositories' = '*'; Repositories = '*'; StorageMigrations = '*'
            ConflictResolution = '*'
        } }
        @{ Paths = 'src/InterfaceDB.Core*/InterfaceDB.Core*.csproj'; Tests = @{
            Core = 'Search|Indexed|OrderedRead|Revision|Review|Radix|Relationship'
            'Storage.SegmentCore' = 'Indexed|Revision|Catalog'; 'Storage.Atlas' = 'Indexed|Revision|SearchIndex'
        } }
        @{ Paths = 'Idb.Libraries/*', 'src/InterfaceDB.Core*/*', 'src/InterfaceDB.Storage.Abstractions/*'; Tests = @{
            Core = '*'; 'Storage.SegmentCore' = 'ProviderTests'; 'Storage.Atlas' = 'ProviderTests'; Repositories = '*'; Transport = '*'
        } }

        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/*PrimaryIndex*.cs'; Tests = @{
            'Storage.SegmentCore' = 'Primary|Checkpoint|Index|Paged|Recovery|Reopen|Compaction|Session'
            Transport = 'ProviderCommittedRead_'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/SegmentCoreBackup.cs'; Tests = @{
            'Storage.SegmentCore' = 'Backup|Restore|Transfer|Recovery|Maintenance'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/SegmentCoreIndependentFiles.cs'; Tests = @{
            'Storage.SegmentCore' = 'Independent|Compaction|Backup|Restore|Recovery|Maintenance'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/SegmentCoreDiagnostics.cs'; Tests = @{
            'Storage.SegmentCore' = 'Diagnostics'
            Transport = 'DatabaseTelemetry'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/Sessions/*'; Tests = @{ 'Storage.SegmentCore' = 'Session'; Transport = 'ProviderCommittedRead_|SegmentCoreEncodedStore' } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/ObjectLogRecordReader.cs'; Tests = @{
            'Storage.SegmentCore' = 'ObjectLog|Session|Window|Corrupt|Recovery'
            Transport = 'Journal|BulkWindows'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/*Transaction*'; Tests = @{
            'Storage.SegmentCore' = 'Transaction|Atomic|Commit|Batch|Journal|Rollback|Recovery|Session'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/*Compaction*', 'InterfaceDB.Storage.SegmentCore/SegmentCore/*Retention*'; Tests = @{
            'Storage.SegmentCore' = 'Compaction|Retention|Retained|Maintenance'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/*Migration*'; Tests = @{
            'Storage.SegmentCore' = 'Migration|Compatibility'; StorageMigrations = '*'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/InterfaceDbProvider/*'; Tests = @{
            'Storage.SegmentCore' = 'ProviderTests|Migration|PerformanceRegression'; StorageMigrations = 'Transfer|Destination'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/ObjectLog/ObjectLogProbeWriter.cs'; Tests = @{
            'Storage.SegmentCore' = 'ObjectLog|SegmentCoreStoreTests'
            Transport = 'ConfiguredHost_MutationWalRecoversAcknowledgedBatchAfterProcessLoss'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/ObjectLog/*'; Tests = @{ 'Storage.SegmentCore' = 'ObjectLog|SegmentCoreStoreTests' } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/*'; Tests = @{ 'Storage.SegmentCore' = '*'; 'Storage.Atlas' = 'Hybrid'; Transport = 'SegmentCoreEncodedStore|ProviderCommittedRead_|SharedSearch_PhaseTrace' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Maintenance*.cs'; Tests = @{ 'Storage.Atlas' = 'Maintenance|Compaction|Hybrid|Retention' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/Internal/SegmentReadHandleCache.cs'; Tests = @{
            'Storage.Atlas' = 'ReadHandle|Scan|Cache|HybridRecovery|ConcurrentCompaction|Session'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/Internal/PartitionWriteScheduler.cs', 'src/InterfaceDB.Storage.Atlas/AtlasPartitionOptions.cs'; Tests = @{
            'Storage.Atlas' = 'Partition|Hybrid|Atomic|Concurrent|Transaction|FixedLayout'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/Sessions/*'; Tests = @{ 'Storage.Atlas' = 'Session|JournalFlush'; Transport = 'ProviderCommittedRead_|DurableJournal_Atlas' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Transaction*'; Tests = @{ 'Storage.Atlas' = 'Transaction|Atomic|Commit|Batch|Rollback|Recovery|Session' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Compaction*', 'src/InterfaceDB.Storage.Atlas/*Retention*'; Tests = @{ 'Storage.Atlas' = 'Compaction|Retention|Retained|Maintenance' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Migration*'; Tests = @{
            'Storage.Atlas' = 'Migration'; StorageMigrations = '*'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Hybrid*', 'src/InterfaceDB.Storage.Atlas/*Placement*'; Tests = @{ 'Storage.Atlas' = 'Hybrid|Partition|Recovery' } }
        @{ Paths = 'tests/InterfaceDB.Storage.Atlas.CrashHost/*', 'src/InterfaceDB.Storage.Atlas/*'; Tests = @{ 'Storage.Atlas' = '*'; 'Transport.Repositories' = 'Atlas'; Transport = 'ProviderCommittedRead_|DurableJournal_Atlas|DurableBatch_Atlas' } }
        @{ Paths = 'src/InterfaceDB.Serialization.Protobuf/ProtobufObjectSerializer.cs', 'src/InterfaceDB.Serialization.Protobuf/EnvelopeReader.cs'; Tests = @{
            'Serialization.Protobuf' = '*'; Transport = 'SerializerPasses_|ServerSearch_Protobuf|ServerSearch_Projected'
        } }
        @{ Paths = 'src/InterfaceDB.Serialization.Protobuf/*'; Tests = @{ 'Serialization.Protobuf' = '*' } }
        @{ Paths = 'src/InterfaceDB.ConflictResolution/*'; Tests = @{ ConflictResolution = '*' } }
        @{ Paths = 'src/InterfaceDB.Repositories/StorageMigrations/*Cleanup*.cs', 'src/InterfaceDB.Repositories/StorageMigrations/Retired*.cs'; Tests = @{
            StorageMigrations = 'Cleanup|Retired|Retirement|MissingSource|Receipt|IncompleteMigration|Retry|Pending'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/StorageMigrations/*History*.cs', 'src/InterfaceDB.Repositories/StorageMigrations/*Fingerprint*.cs'; Tests = @{
            StorageMigrations = 'Version|Encrypt|Schema|Migration|Receipt|Relocation|Skipped|Upgrade'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/StorageMigrations/*'; Tests = @{ StorageMigrations = '*' } }
        @{ Paths = 'src/InterfaceDB.Repositories/Peers/*', 'src/InterfaceDB.Transport.Repositories/Peers/*'; Tests = @{ 'Transport.Repositories' = 'PeerReplicatedRepositoryTests|Peer_OverlappingLocal' } }
        @{ Paths = 'src/InterfaceDB.Repositories/RepositoryRetryBackoff.cs'; Tests = @{
            Repositories = 'Retry|Backoff|Recoverable'; 'Transport.Repositories' = 'Retry|Recovery|Reconnect'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/*Revision*.cs'; Tests = @{
            Repositories = 'Revision|Synchronize|Save|Conflict|Delete|LogicalEnvelope'
            'Transport.Repositories' = 'Composition_|Recovery_|Conflict|UserScopedCache'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/Resilient*Envelope*.cs'; Tests = @{
            Repositories = 'Envelope|Metadata|Inspection|Synchronize|Save|Delete|File'
            'Transport.Repositories' = 'Composition_|Managed|Conflict'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/*ChangeSignal.cs', 'src/InterfaceDB.Repositories/*NotificationAdapter.cs', 'src/InterfaceDB.Repositories/*FeedbackGuard.cs'; Tests = @{
            Repositories = 'Change|Invalidat|Subscribers|RealProvider|Synchronize'
            'Transport.Repositories' = 'Push_|Composition_|Loop_|Recovery_'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/*Repository.Delta.cs', 'src/InterfaceDB.Repositories/*SynchronizationState*.cs'; Tests = @{
            Repositories = 'Synchroniz|ChangeHints|Invalidat|Pending|Delete|Save'
            'Transport.Repositories' = 'Delta_|Recovery_|Composition_|Loop_'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/*ServiceCollectionExtensions.cs'; Tests = @{
            Repositories = 'DependencyInjection|Composition|RealProvider|Constructor'
            'Transport.Repositories' = 'Composition_|Managed|Registration'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/ResilientRepository.Composition.cs'; Tests = @{
            Repositories = 'LocalRemote|Invalidat|Composition|PreferredIndexTracksCommitted'
            'Transport.Repositories' = 'Composition_|LocalFirstMemory_|LocalFirst_Slow|UserScopedCache_|Loop_|Recovery_'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/ResilientRepository.Queries.cs', 'src/InterfaceDB.Repositories/RepositoryReadPreference.cs'; Tests = @{
            Repositories = 'Preferred|Queries|Read|Authoritative|Invalidat|Synchronize'
            'Transport.Repositories' = 'Composition_|Recovery_|UserScopedCache|Managed|QueryPage_|ComposedRelationship'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/*'; Tests = @{ Repositories = '*'; 'Transport.Repositories' = 'Composition_|Managed|Synchronized|Recovery' } }
        @{ Paths = 'src/InterfaceDB.Transport.Atlas/*'; Tests = @{ 'Transport.Repositories' = 'Atlas' } }
        @{ Paths = 'src/InterfaceDB.Transport.Repositories/*KeyMigration.cs'; Tests = @{
            'Transport.Repositories' = 'ManagedKeys_|UserScopedCache|Version_|Managed'
        } }
        @{ Paths = 'src/InterfaceDB.Transport.Repositories/Repositories/SynchronizedRecordAccess.cs'; Tests = @{
            'Transport.Repositories' = 'RecordAccess_|Composition_|Conflict|Delta_'
        } }
        @{ Paths = 'src/InterfaceDB.Transport.Repositories/*Managed*.cs'; Tests = @{
            'Transport.Repositories' = 'Managed|Registration|Recovery_|InterfaceScopes|UserScopedCache|Version_|Composition_|Atlas|RecordAccess_'
        } }
        @{ Paths = 'src/InterfaceDB.Transport.Repositories/*'; Tests = @{ 'Transport.Repositories' = '*' } }

        @{ Paths = 'InterfaceDB.Authentication/Accounts/*', 'InterfaceDB.Transport/Accounts/*'; Tests = @{
            Authentication = 'LocalAccount'; Transport = 'NativeAccount|ConnectionLogin_|Reuse_Provider'; Studio = 'PasswordSession'
        } }
        @{ Paths = 'InterfaceDB.Authentication/ProviderAuthentication.cs'; Tests = @{
            Authentication = 'LocalAccount|Provider|Identity|Jwt'; Transport = 'NativeAccount|ConnectionLogin_|Reuse_|Jwt|Authentication|AccountSwitch'
            Studio = 'PasswordSession|SignIn|Access'
        } }
        @{ Paths = 'InterfaceDB.Authentication/ClientCredentials*'; Tests = @{ Authentication = 'ClientCredentials'; Transport = 'Token' } }
        @{ Paths = 'InterfaceDB.Authentication/Jwt*'; Tests = @{ Authentication = 'Jwt'; Transport = 'Jwt|Token|Authentication'; Studio = 'SignIn|Access' } }
        @{ Paths = 'InterfaceDB.Authentication/*'; Tests = @{ Authentication = '*'; Transport = 'Jwt|Token|Authentication'; Studio = 'SignIn|Access' } }
        @{ Paths = 'InterfaceDB.Transport/TransportTelemetry.cs'; Tests = @{
            Transport = 'DatabaseTelemetry|Token|Admission|Connection|Diagnostic'
        } }
        @{ Paths = 'InterfaceDB.Transport/TlsHandshakeStream.cs'; Tests = @{
            Transport = 'Token|Connection|Tls|Certificate|Admission|Handshake'
            'Transport.Repositories' = 'Connection|Recovery_|Handshake|Token'
        } }
        @{ Paths = 'InterfaceDB.Transport/TcpRouteBinding.cs'; Tests = @{
            Transport = 'Routing|Connection|Token'
            Networking = 'TcpRouting|Route'
        } }
        @{ Paths = 'InterfaceDB.Transport/RepositoryRevisionStore.cs'; Tests = @{
            Transport = 'Clock|Revision|Keyed_|Delta_|Conflict|RecordAccess_|SnapshotBounds'
            'Transport.Repositories' = 'Delta_|Recovery_|Composition_|Conflict|RecordAccess_'
        } }
        @{ Paths = 'InterfaceDB.Transport/ContractDescriptor.cs'; Tests = @{
            Transport = 'Contract|Describe|Schema|Version_'
            'Transport.Repositories' = 'Contract|Describe|Managed|Version_'
        } }
        @{ Paths = 'InterfaceDB.Transport/GenerationStore.cs', 'InterfaceDB.Transport/VersionedTcpStore.cs'; Tests = @{
            Transport = 'Version|Schema|Revision|Migration|Conflict|Delta_|Contract|MutationWal_'
            'Transport.Repositories' = 'Version|Schema|Migration|Recovery_|Composition_'
        } }
        @{ Paths = 'InterfaceDB.Transport/Search/*Checkpoint*.cs', 'InterfaceDB.Transport/Search/*SearchIndexStore.cs'; Tests = @{
            Transport = 'ServerSearch_Local|ServerSearch_ProjectedWarmMiss|ServerSearch_ProjectedRejectsStale|ServerSearch_ProjectedRetention'
        } }
        @{ Paths = 'InterfaceDB.Transport/Search/*', 'InterfaceDB.Transport/Repositories/TcpRepository.ServerSearch.cs'; Tests = @{
            Transport = 'ServerSearch_|TrackedSearch_|InlineRead_|SnapshotDecoding_|TitanCommittedRead_|ProviderCommittedRead_|PublishedSearch_|ScalarEnvelope_|PropertyAccess'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepositorySessions.cs', 'InterfaceDB.Transport/RepositoryLeaseProtocol.cs', 'InterfaceDB.Transport/TcpStoreHost.Leases.cs'; Tests = @{
            Transport = 'Reuse_|ServerSearch_|Keyed_|ConnectionLogin_|InlineRead_|RepositoryRenewal_|RepositoryFeatures_|BusyAdmission|NegotiatedSmallPages|TitanCommittedRead_|ProviderCommittedRead_'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/RepositorySearchIndex.cs', 'InterfaceDB.Transport/Repositories/RemoteEnvelopeRepository.Search.cs'; Tests = @{
            Transport = 'TrackedSearch_|IndependentClientsRefreshIndexes'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/RemoteEnvelopeRepository.Snapshots.cs'; Tests = @{
            Transport = 'SnapshotDecoding_|SnapshotBounds|SerializerPasses_|TrackedSearch_|ServerSearch_|Delta_|RecordAccess_|NegotiatedSmallPages'
            'Transport.Repositories' = 'Recovery_|Delta_|Composition_'
        } }
        @{ Paths = 'InterfaceDB.Transport/EncodedEnvelopeSerializer.cs'; Tests = @{
            Transport = 'Serializer|Serialization|RecordAccess_|ScopedKeys_|SnapshotDecoding_|ServerSearch_|Keyed_'
            'Transport.Repositories' = 'Serializer_|ManagedKeys_|RecordAccess_'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/RepositoryKeyDirectory.cs', 'InterfaceDB.Transport/Repositories/RemoteEnvelopeRepository.Keyed.cs'; Tests = @{
            Transport = 'SkipUnchanged_|ScalarEnvelope_|Keyed_|BatchMutationReads_|TrackedSearch_|ServerSearch_|IndependentClientsRefreshIndexes|ConflictReadCurrent|SnapshotBounds|NegotiatedSmallPages'
            'Transport.Repositories' = 'IndependentClientsRefreshIndexes|ConflictReadCurrent|SnapshotBounds|NegotiatedSmallPages|Recovery'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/BoundTokenProvider.cs'; Tests = @{
            Transport = 'Token|AccountSwitch|Identity|Authentication'
            'Transport.Repositories' = 'Token|AccountSwitch|Identity|Authentication'
        } }
        @{ Paths = 'InterfaceDB.Transport/JournaledEncodedEnvelopeStore*.cs'; Tests = @{
            'Storage.Blocks' = 'TitanJournal'; 'Storage.SegmentCore' = 'MutationWal_|CommitJournalFlushFailure|Session'
            'Storage.Atlas' = 'JournalFlush|JournalSession'
            Transport = '*'; 'Transport.Repositories' = '*'
        } }
        @{ Paths = 'InterfaceDB.Transport/SegmentCoreEncodedEnvelopeStore*.cs'; Tests = @{
            Transport = 'SegmentCoreEncodedStore|Journal|Partition|Delta_|Cursor|BatchMutationReads_|BulkWindows|TrackedSearch_|ServerSearch_|Keyed_|AtomicBatch|PolicyReview|MutationWal|Version_MasterMigrates|ProviderCommittedRead_|SharedSearch_PhaseTrace'
            'Storage.SegmentCore' = 'MutationWal_|CommitJournalFlushFailure'
            'Transport.Repositories' = 'SegmentCoreEncodedStore|Journal|Partition|Delta_|Cursor|AtomicBatch|Recovery'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepository.KeyMigration.cs'; Tests = @{
            Transport = 'ScopedKeys_'; 'Transport.Repositories' = 'ManagedKeys_'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepository.Delta.cs'; Tests = @{
            Transport = 'Delta_|StorageAccess_|ChangeHintsAndDeltas|BatchAndDelta|Cursor|SnapshotDecoding_'
            'Transport.Repositories' = 'Delta_|Cursor|Composition_|Recovery_'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepository.RecordReader.cs'; Tests = @{
            Transport = 'Keyed_|RecordAccess_|SerializerPasses_|SnapshotBounds|NegotiatedSmallPages|InlineRead_'
            'Transport.Repositories' = 'RecordAccess_|SnapshotBounds|NegotiatedSmallPages'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/ITcpAdmissionRetryPolicy.cs'; Tests = @{
            Transport = 'BusyAdmission|Backoff|Admission'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepository.Composition.cs', 'Idb.Libraries/Repositories/IRepositoryWriteSession.cs'; Tests = @{
            Transport = 'CacheIdentity|AccountSwitch|Offline|Unavailable|Scope|Version_'
            'Transport.Repositories' = 'Composition|Recovery_|Delta_|Managed|Scope|CacheIdentity|Offline|Unavailable'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/TcpRepositoryServiceCollectionExtensions.cs'; Tests = @{
            Transport = 'Serializer_|TcpLifetime_|RoutingIsOptional|AttributedLink|TrackedSearch_Resolves|ServerSearch_IndexedTextRadix|ContractPolicy|Registration'
            'Transport.Repositories' = 'Serializer_|ContractPolicy|Composition_|Managed'
        } }
        @{ Paths = 'InterfaceDB.Transport/Repositories/RemoteEnvelopeRepository.cs'; Tests = @{
            Transport = 'SkipUnchanged_|ScalarEnvelope_|RecordIdentity_|RecordAccess_|SnapshotBounds|Keyed_|SerializerPasses_|IndependentClientsRefreshIndexes|ConflictReadCurrent|NegotiatedSmallPages|ServerSearch_Projected|Delta_|TrackedSearch_'
            'Transport.Repositories' = 'RecordAccess_|ConflictReadCurrent|SnapshotBounds|NegotiatedSmallPages|IndependentClientsRefreshIndexes|Delta_|Composition_'
        } }
        @{ Paths = 'InterfaceDB.Transport/Records/TcpRecordProofs.cs', 'InterfaceDB.Transport/Repositories/RecordIdentityBindings.cs',
            'InterfaceDB.Transport/Repositories/RecordViewLifecycle.cs', 'InterfaceDB.Transport/Records/TcpRecordProtocol.cs',
            'InterfaceDB.Transport/Records/TcpRecordSession.cs', 'InterfaceDB.Transport/Records/TcpRecordEndpoint.cs'; Tests = @{
            Transport = 'RecordIdentity_|RecordAccess_|TcpRecordProjectionBuffer|TcpLifetime_|ServerSearch_Projected|ServerSearch_RejectsUndeclared|ContextBound|ScopedKeys_'
            'Transport.Repositories' = 'RecordAccess_'
        } }
        @{ Paths = 'InterfaceDB.Transport/Records/*', 'InterfaceDB.Transport/Repositories/*Record*'; Tests = @{
            Transport = 'Record|Keyed|Encryption|Field|ServerSearch_Projected|ServerSearch_RejectsUndeclared'; 'Transport.Repositories' = 'Record|Keyed|Encryption|Field'
        } }
        @{ Paths = 'InterfaceDB.Transport/*Subscription*'; Tests = @{
            Transport = 'Push_|Subscription|Notification|Recovery'; 'Transport.Repositories' = 'Push_|Subscription|Notification|Recovery'
        } }
        @{ Paths = 'InterfaceDB.Transport/*Policy*', 'InterfaceDB.Transport/*Access*', 'InterfaceDB.Transport/*Partition*', 'InterfaceDB.Transport/*Scoped*'; Tests = @{
            Transport = 'Policy|Access|Partition|Scoped|Tenant|Subject|Claim|ServerSearch_Rechecks|ServerSearch_Rejects'
            'Transport.Repositories' = 'Policy|Access|Partition|Scoped|Tenant|Subject|Claim|Managed'
        } }
        @{ Paths = 'InterfaceDB.Transport/TcpStoreHost.cs'; Tests = @{
            Transport = 'TcpTransportTests|HostProcessTests|TransportBoundary|NativeAccount|JwtTransport|ConnectionLogin_|InlineRead_|Reuse_|Admission|Authentication|Authorization|Policy|Subscription|Push_|RecordIdentity_|RecordAccess_|ServerSearch_|Keyed_|Scope|Handshake|Clock|Revision|AtomicBatch'
            'Transport.Repositories' = 'Handshake|Subscription|Push_|Connection|RecordAccess_|AccountSwitch|Scope|Recovery_|Composition_|Conflict|Delta_'
        } }
        @{ Paths = 'InterfaceDB.Transport/TransportContracts.cs', 'InterfaceDB.Transport/EncodedStoreContracts.cs'; Tests = @{
            Transport = 'FrameCodec|TransportBoundary|TcpTransportTests|JwtTransport|NativeAccount|Limits|Policy|Scope|Handshake|RecordIdentity_|RecordAccess_|Keyed_|ConnectionLogin_|ServerSearch_|AtomicBatch|SnapshotBounds|Schema'
            'Transport.Repositories' = 'FrameCodec|TransportBoundary|RecordAccess_|Scope|Handshake|Schema|SnapshotBounds|AtomicBatch|Delta_|Composition_'
        } }
        @{ Paths = 'InterfaceDB.Transport/TransportFrameCodec.cs'; Tests = @{
            Transport = 'FrameCodec|TransportBoundary|ConnectionLogin_|InlineRead_|Reuse_|Keyed_|ServerSearch_|RecordIdentity_|RecordAccess_'; 'Transport.Repositories' = 'FrameCodec|TransportBoundary|Peer|RecordAccess_'
        } }
        @{ Paths = 'samples/InterfaceDB.TcpStore.Host/LocalIndexHostConfiguration.cs'; Tests = @{
            Transport = 'RecordAccess_LocalIndex|RecordAccess_HostProcess|ServerSearch_LocalSegmentCore'
        } }
        @{ Paths = 'samples/InterfaceDB.TcpStore.Host/*'; Tests = @{ Transport = 'HostProcessTests|NativeAccount|RecordAccess_|Connection|ContractPolicy' } }
        @{ Paths = 'InterfaceDB.Transport/*'; Tests = @{ Transport = '*'; 'Transport.Repositories' = '*' } }
        @{ Paths = 'src/InterfaceDB.Networking.DynamicServers/SampledServerTelemetry.cs', 'src/InterfaceDB.Networking.DynamicServers/ServerRouteTester.cs'; Tests = @{
            'Networking.DynamicServers' = 'Monitoring|Placement|Recovery'
        } }
        @{ Paths = 'src/InterfaceDB.Networking.DynamicServers/ServerPlanner.cs', 'src/InterfaceDB.Networking.DynamicServers/ServerDemand.cs'; Tests = @{
            'Networking.DynamicServers' = 'Placement|Range|Monitoring|Recovery'
        } }
        @{ Paths = 'src/InterfaceDB.Networking.DynamicServers/ServerShell.cs', 'src/InterfaceDB.Networking.DynamicServers/ShellOperations.cs'; Tests = @{
            'Networking.DynamicServers' = 'Lifecycle|Recovery|Range'
        } }
        @{ Paths = 'src/InterfaceDB.Networking/PublicationRouting.cs'; Tests = @{ Networking = 'PublicationRouting|Route|Group' } }
        @{ Paths = 'src/InterfaceDB.Networking/EchoRouteProbe.cs', 'src/InterfaceDB.Networking/StagedRouteTest.cs'; Tests = @{
            Networking = 'Probe|Route|MeasuredPath'
            'Networking.DynamicServers' = 'Monitoring|Placement'
        } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/MeasuredPath.cs'; Tests = @{ Networking = 'MeasuredPath|Route|Probe|TcpRouting|Relay|Group' } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/Route*.cs', 'src/InterfaceDB.Networking.P2P/Routing*.cs'; Tests = @{
            Networking = 'Route|Routing|MeasuredPath|Probe|Group|Relay'
        } }
        @{ Paths = 'src/InterfaceDB.Networking.DynamicServers/*', 'samples/InterfaceDB.Networking.DynamicServers.Demo/*'; Tests = @{ 'Networking.DynamicServers' = '*' } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/Groups/*', 'src/InterfaceDB.Networking/Groups/*'; Tests = @{ Networking = 'Group|Publication' } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/Bandwidth/*', 'src/InterfaceDB.Networking/Bandwidth/*'; Tests = @{ Networking = 'Bandwidth|Relay|HubLoad' } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/*', 'samples/InterfaceDB.Networking.Demo/*'; Tests = @{ Networking = '*' } }
        @{ Paths = 'src/InterfaceDB.Networking/*'; Tests = @{ Networking = '*'; 'Networking.DynamicServers' = '*' } }
        @{ Paths = 'src/InterfaceDB.Studio.Transport/KeycloakDeviceSignIn.cs'; Tests = @{
            Studio = 'KeycloakDeviceSignIn|StudioAccess|StudioTransport'
        } }
        @{ Paths = 'src/InterfaceDB.Studio.Transport/*'; Tests = @{
            Studio = 'StudioTransport|StudioAccess|PasswordSession|KeycloakDeviceSignIn|StudioView'
        } }
        @{ Paths = 'src/InterfaceDB.Studio.Core/*Layer*.cs', 'src/InterfaceDB.Studio.Core/*Cache*.cs'; Tests = @{
            Studio = 'StudioLayer|StudioReportScan|StudioView|StudioAccess|SampleWorkspace'
        } }
        @{ Paths = 'src/InterfaceDB.Studio.Core/StudioSchema.cs', 'src/InterfaceDB.Studio.Core/StudioProjection.cs'; Tests = @{
            Studio = 'StudioView|StudioAccess|StudioReportScan|StudioTransport|StudioLayer|SampleWorkspace'
        } }
        @{ Paths = 'src/InterfaceDB.Studio/*.razor*', 'src/InterfaceDB.Studio/Studio*.cs'; Tests = @{
            Studio = 'StudioView|StudioLayer|StudioReportScan|SampleWorkspace'
        } }
        @{ Paths = 'samples/InterfaceDB.Studio*/*'; Tests = @{ Studio = 'SampleWorkspace|StudioView|StudioReportScan|StudioTransport' } }
        @{ Paths = 'src/InterfaceDB.Studio*/*', 'apps/InterfaceDB.Studio*/*', 'samples/InterfaceDB.Studio*/*'; Tests = @{ Studio = '*' } }
    )
}
