# First matching rule wins per edited production file. Independent changes are combined.
# Keys name the projects in TestProjects.json without InterfaceDB. and .Tests.
# Values match test classes or methods (VSTest FullyQualifiedName contains). * runs the suite.
@{
    Areas = @(
        @{ Paths = 'Idb.Analyzers/OrdinalSearchAnalyzer.cs'; Tests = @{ Analyzers = 'OrdinalSearchAnalyzerTests' } }
        @{ Paths = 'Idb.Analyzers/InterfaceDbBaselineAnalyzer.cs'; Tests = @{ Analyzers = 'InterfaceDbBaselineAnalyzerTests' } }
        @{ Paths = 'Idb.Analyzers/*'; Tests = @{ Analyzers = '*' } }

        @{ Paths = 'Idb.Libraries/*/SearchIndexStore.Relationships.cs'; Tests = @{ Core = 'Search|Indexed|Relationship' } }
        @{ Paths = 'samples/InterfaceDB.Relationships/*'; Tests = @{ Core = 'Relationship' } }
        @{ Paths = 'samples/InterfaceDB.LocalRemote.Client/*'; Tests = @{ Repositories = '*'; 'Transport.Repositories' = 'LocalRemote|Peer' } }
        @{ Paths = 'samples/InterfaceDB.TcpRepository.Client/*', 'samples/InterfaceDB.TcpStore.Client/*'; Tests = @{ Transport = 'HostProcess|Record|Profile' } }
        @{ Paths = 'samples/InterfaceDB.LegacyMaintenance/*', 'MigrationTool/*'; Tests = @{ Core = 'Migration|Legacy'; StorageMigrations = '*' } }
        @{ Paths = 'IdbDemoStorage/*', 'InterfaceDb.ConsoleApp/*'; Tests = @{ Core = 'File|Migration|Relationship' } }
        @{ Paths = 'src/InterfaceDB.Core*/Indexes/*', 'Idb.Libraries/*/Indexes/*', 'Idb.Libraries/*/*SearchIndex*'; Tests = @{
            Core = 'Search|Indexed|IndexMaintenance|ReviewFollowup|ReviewRegression|MemoryRepository|RelationshipQuery|BackgroundIndex|Radix'
            'Storage.SegmentCore' = 'Indexed|SearchIndex'
            'Storage.Atlas' = 'Indexed|SearchIndex'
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
        @{ Paths = 'Idb.Libraries/*/*Relationship*'; Tests = @{ Core = 'Relationship'; Transport = 'Relationship|AttributedLink' } }
        @{ Paths = 'Idb.Libraries/*/Reporting/*'; Tests = @{ Core = 'MemoryRepository'; Studio = 'Report|Layer' } }
        @{ Paths = 'Idb.Libraries/*/Memory/*', 'Idb.Libraries/*/MemoryRepository*', 'src/InterfaceDB.Storage.Memory/*', 'src/InterfaceDB.Storage.Abstractions/Memory/*'; Tests = @{
            Core = 'MemoryRepository'; Studio = 'Layer'
        } }
        @{ Paths = 'Idb.Libraries/*/Maintenance/*Notification*', 'Idb.Libraries/*/MaintenanceNotification*'; Tests = @{
            Core = 'Maintenance|Compaction'; 'Storage.SegmentCore' = 'Maintenance|Compaction'; 'Storage.Atlas' = 'Maintenance|Compaction'
        } }
        @{ Paths = 'Idb.Libraries/*/*Notification*', 'Idb.Libraries/*/*PubSub*'; Tests = @{
            Core = 'Notification|PubSub|Subscription|MemoryRepository'
            Repositories = 'Subscription|ChangePublisher'
            Transport = 'Subscription|Notification'
            'Transport.Repositories' = 'Subscription|Notification'
        } }
        @{ Paths = 'Idb.Libraries/*/Cache/*', 'Idb.Libraries/*/*Cache*'; Tests = @{
            Core = 'Cache|MemoryRepository|Retained'
            'Storage.SegmentCore' = 'Cache'; 'Storage.Atlas' = 'Cache'
        } }
        @{ Paths = 'Idb.Libraries/*/*Encrypt*', 'Idb.Libraries/*/*Rollback*'; Tests = @{
            Core = 'Encrypt|Context|Rollback|Security'
            'Storage.SegmentCore' = 'Encrypt|Security|Rollback|Context'
            'Storage.Atlas' = 'Encrypt|Security|Rollback|Context'
            Transport = 'Encrypt|Context|KeyMigration'; StorageMigrations = 'Encrypt'
        } }
        @{ Paths = 'Idb.Libraries/*/Serialization/*'; Tests = @{
            Core = 'Serializ|Envelope|Encrypt|Context|TransferBoundary|Security'
            'Serialization.Protobuf' = '*'; Transport = 'Serializ|FrameCodec|RoundTrip'
            'Storage.SegmentCore' = 'Serializ|Context'; 'Storage.Atlas' = 'Serializ|Context'
        } }
        @{ Paths = 'Idb.Libraries/*/Migrations/*', 'Idb.Libraries/*/Maintenance/Legacy/*'; Tests = @{
            Core = 'Migration|RevisionCompatibility'; StorageMigrations = '*'
            'Storage.SegmentCore' = 'Migration'; 'Storage.Atlas' = 'Migration'
        } }
        @{ Paths = 'Idb.Libraries/*/Maintenance/*', 'Idb.Libraries/*/*Compaction*'; Tests = @{
            Core = 'Compaction'; 'Storage.SegmentCore' = 'Maintenance|Compaction'; 'Storage.Atlas' = 'Maintenance|Compaction'
        } }
        @{ Paths = 'Idb.Libraries/Diagnostics/*'; Tests = @{
            Core = 'Telemetry'; Transport = 'Telemetry'; 'Storage.Atlas' = 'Telemetry'; 'Storage.SegmentCore' = 'Diagnostics'
        } }
        @{ Paths = 'Idb.Libraries/*/Networking/*', 'Idb.Libraries/*/NetworkManager*'; Tests = @{ Networking = '*' } }
        @{ Paths = 'Idb.Libraries/*/InMemory*EnvelopeKeyFactory*', 'Idb.Libraries/*/FlatFileStorageIdentityFactory*'; Tests = @{ Core = 'StorageIdentity|Factory|Envelope|Revision' } }
        @{ Paths = 'src/InterfaceDB.Storage.File/Segments/*'; Tests = @{ 'Storage.SegmentCore' = 'SegmentCoreStore|ObjectLog'; 'Storage.Atlas' = 'Hybrid|Recovery' } }
        @{ Paths = 'Idb.Libraries/*/FileEnvelope*', 'Idb.Libraries/*/*FileName*', 'src/InterfaceDB.Storage.File/*', 'src/InterfaceDB.Storage.Abstractions/Files/*'; Tests = @{
            Core = 'File|Directory|Locking|Rollback|Transfer|CachedEnvelope|Review|Revision'
            StorageMigrations = '*'; Repositories = 'File|RealProvider'
            'Storage.SegmentCore' = 'Durable|Flush|Transfer'; 'Storage.Atlas' = 'Durable|Flush|Transfer'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Abstractions/Records/*'; Tests = @{
            'Storage.SegmentCore' = 'Session'; 'Storage.Atlas' = 'Session'
        } }
        @{ Paths = 'Idb.Libraries/Implementation/Repositories/Embedded/*'; Tests = @{
            Core = 'Cache|File|Review|Retained|Revision|Notification|Security'
            'Storage.SegmentCore' = 'ProviderTests'; 'Storage.Atlas' = 'ProviderTests'
        } }
        @{ Paths = 'src/InterfaceDB.Core*/InterfaceDB.Core*.csproj'; Tests = @{
            Core = 'Search|Indexed|IndexMaintenance|OrderedRead|Revision|Review|BackgroundIndex|Radix|Relationship'
            'Storage.SegmentCore' = 'Indexed|Revision|SearchIndex'; 'Storage.Atlas' = 'Indexed|Revision|SearchIndex'
        } }
        @{ Paths = 'Idb.Libraries/*', 'src/InterfaceDB.Core*/*', 'src/InterfaceDB.Storage.Abstractions/*'; Tests = @{
            Core = '*'; 'Storage.SegmentCore' = 'ProviderTests'; 'Storage.Atlas' = 'ProviderTests'; Repositories = '*'; Transport = '*'
        } }

        @{ Paths = 'InterfaceDB.Storage.SegmentCore/Sessions/*'; Tests = @{ 'Storage.SegmentCore' = 'Session' } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/*Transaction*'; Tests = @{
            'Storage.SegmentCore' = 'Transaction|Atomic|Commit|Batch|Journal|Rollback|Recovery|Session'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/SegmentCore/*Compaction*', 'InterfaceDB.Storage.SegmentCore/SegmentCore/*Retention*'; Tests = @{
            'Storage.SegmentCore' = 'Compaction|Retention|Retained|Maintenance'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/*Migration*', 'InterfaceDB.Storage.SegmentCore/*Legacy*'; Tests = @{
            'Storage.SegmentCore' = 'Migration|Legacy|Compatibility'; StorageMigrations = '*'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/InterfaceDbProvider/*'; Tests = @{
            'Storage.SegmentCore' = 'ProviderTests|Migration|PerformanceRegression'; StorageMigrations = 'SegmentCore|Destination'
        } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/ObjectLog/*'; Tests = @{ 'Storage.SegmentCore' = 'ObjectLog|SegmentCoreStoreTests' } }
        @{ Paths = 'InterfaceDB.Storage.SegmentCore/*'; Tests = @{ 'Storage.SegmentCore' = '*'; 'Storage.Atlas' = 'Hybrid'; Transport = 'SegmentCoreEncodedStore' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/Sessions/*'; Tests = @{ 'Storage.Atlas' = 'Session' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Transaction*'; Tests = @{ 'Storage.Atlas' = 'Transaction|Atomic|Commit|Batch|Journal|Rollback|Recovery|Session' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Compaction*', 'src/InterfaceDB.Storage.Atlas/*Retention*'; Tests = @{ 'Storage.Atlas' = 'Compaction|Retention|Retained|Maintenance' } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Migration*', 'src/InterfaceDB.Storage.Atlas/*Legacy*'; Tests = @{
            'Storage.Atlas' = 'Migration|Legacy|Compatibility'; StorageMigrations = '*'
        } }
        @{ Paths = 'src/InterfaceDB.Storage.Atlas/*Hybrid*', 'src/InterfaceDB.Storage.Atlas/*Placement*'; Tests = @{ 'Storage.Atlas' = 'Hybrid|Placement|Partition|Recovery' } }
        @{ Paths = 'tests/InterfaceDB.Storage.Atlas.CrashHost/*', 'src/InterfaceDB.Storage.Atlas/*'; Tests = @{ 'Storage.Atlas' = '*'; 'Transport.Repositories' = 'Atlas' } }
        @{ Paths = 'src/InterfaceDB.Serialization.Protobuf/*'; Tests = @{ 'Serialization.Protobuf' = '*' } }
        @{ Paths = 'src/InterfaceDB.ConflictResolution/*'; Tests = @{ ConflictResolution = '*' } }
        @{ Paths = 'src/InterfaceDB.Repositories/StorageMigrations/*'; Tests = @{ StorageMigrations = '*' } }
        @{ Paths = 'src/InterfaceDB.Repositories/Peers/*', 'src/InterfaceDB.Transport.Repositories/Peers/*'; Tests = @{ 'Transport.Repositories' = 'PeerReplicatedRepositoryTests' } }
        @{ Paths = 'src/InterfaceDB.Repositories/RepositoryRetryBackoff.cs'; Tests = @{
            Repositories = 'Retry|Backoff|Recovery'; 'Transport.Repositories' = 'Retry|Recovery|Reconnect'
        } }
        @{ Paths = 'src/InterfaceDB.Repositories/*'; Tests = @{ Repositories = '*'; 'Transport.Repositories' = 'LocalRemote|Managed|Synchronized|Recovery' } }
        @{ Paths = 'src/InterfaceDB.Transport.Atlas/*'; Tests = @{ 'Transport.Repositories' = 'Atlas' } }
        @{ Paths = 'src/InterfaceDB.Transport.Repositories/*'; Tests = @{ 'Transport.Repositories' = '*' } }

        @{ Paths = 'InterfaceDB.Authentication/Accounts/*', 'InterfaceDB.Transport/Accounts/*'; Tests = @{
            Authentication = 'LocalAccount'; Transport = 'NativeAccount'; Studio = 'PasswordSession'
        } }
        @{ Paths = 'InterfaceDB.Authentication/ClientCredentials*'; Tests = @{ Authentication = 'ClientCredentials'; Transport = 'Token' } }
        @{ Paths = 'InterfaceDB.Authentication/Jwt*'; Tests = @{ Authentication = 'Jwt'; Transport = 'Jwt|Token|Authentication'; Studio = 'SignIn|Access' } }
        @{ Paths = 'InterfaceDB.Authentication/*'; Tests = @{ Authentication = '*'; Transport = 'Jwt|Token|Authentication'; Studio = 'SignIn|Access' } }
        @{ Paths = 'InterfaceDB.Transport/Records/*', 'InterfaceDB.Transport/Repositories/*Record*'; Tests = @{
            Transport = 'Record|Keyed|Encryption|Field'; 'Transport.Repositories' = 'Record|Keyed|Encryption|Field'
        } }
        @{ Paths = 'InterfaceDB.Transport/*Subscription*'; Tests = @{
            Transport = 'Subscription|Notification|Recovery'; 'Transport.Repositories' = 'Subscription|Notification|Recovery'
        } }
        @{ Paths = 'InterfaceDB.Transport/*Policy*', 'InterfaceDB.Transport/*Access*', 'InterfaceDB.Transport/*Partition*', 'InterfaceDB.Transport/*Scoped*'; Tests = @{
            Transport = 'Policy|Access|Partition|Scoped|Tenant|Subject|Claim'
            'Transport.Repositories' = 'Policy|Access|Partition|Scoped|Tenant|Subject|Claim|Managed'
        } }
        @{ Paths = 'InterfaceDB.Transport/MessagePackFrameCodec.cs'; Tests = @{
            Transport = 'FrameCodec|TransportBoundary'; 'Transport.Repositories' = 'FrameCodec|TransportBoundary|Peer'
        } }
        @{ Paths = 'InterfaceDB.Transport/*', 'samples/InterfaceDB.TcpStore.Host/*'; Tests = @{ Transport = '*'; 'Transport.Repositories' = '*' } }
        @{ Paths = 'src/InterfaceDB.Networking.DynamicServers/*', 'samples/InterfaceDB.Networking.DynamicServers.Demo/*'; Tests = @{ 'Networking.DynamicServers' = '*' } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/Groups/*', 'src/InterfaceDB.Networking/Groups/*'; Tests = @{ Networking = 'Group|Publication' } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/Bandwidth/*', 'src/InterfaceDB.Networking/Bandwidth/*'; Tests = @{ Networking = 'Bandwidth|Relay|HubLoad' } }
        @{ Paths = 'src/InterfaceDB.Networking.P2P/*', 'samples/InterfaceDB.Networking.Demo/*'; Tests = @{ Networking = '*' } }
        @{ Paths = 'src/InterfaceDB.Networking/*'; Tests = @{ Networking = '*'; 'Networking.DynamicServers' = '*' } }
        @{ Paths = 'src/InterfaceDB.Studio*/*', 'apps/InterfaceDB.Studio*/*', 'samples/InterfaceDB.Studio*/*'; Tests = @{ Studio = '*' } }
    )
}
