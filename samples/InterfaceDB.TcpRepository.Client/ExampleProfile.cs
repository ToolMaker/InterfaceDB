// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;

namespace InterfaceDB.Development.Samples.TcpRepository;

[StorageScope(VersionTag = "1.0.0")]
[SearchIndex]
public interface IExampleProfile : IStoredContract<IExampleProfile>
{
    [SearchIndex(SearchIndexMode.Exact)]
    string DisplayName { get; set; }
    int Counter { get; set; }
}

public sealed class ExampleProfile : IExampleProfile
{
    public string DisplayName { get; set; } = "";
    public int Counter { get; set; }
    [IgnoreDataMember] public IObjectEnvelope<IExampleProfile>? Envelope { get; private set; }
}

public sealed class ExampleProfileConfig : IDbContractConfigDto<IExampleProfile>
{
    public string EnvelopeDICacheKey => "example-profiles";
    public string ContractName => "ExampleProfile";
    public string FileExtension => ".mpk";
    public string? ImplementationsPath => null;
    public string? ContractPath => null;
    public string? MigrationsPath => null;
    public string? DataRoot => null;
    public string? ActiveVersion => "1.0.0";
    public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
    public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
    public StoragePolicy? StoragePolicy => null;

    public static CompatibilityManifest Manifest { get; } = new()
    {
        ApiVersion = "InterfaceDB-remote-v1", StorageEngine = "SegmentCore", StorageFormat = "repository-example-v1",
        EnvelopeFormat = TcpRepositoryOptions<IExampleProfile>.EnvelopeFormat, ContractIdentity = "ExampleProfile",
        ContractVersion = "1.0.0", ContractSchemaHash = "example-profile-display-name-counter-v1",
        ImplementationManifestHash = "InterfaceDB.TcpRepository.Client:ExampleProfile:v1", IndexDefinitionHash = "display-name-exact-v1"
    };

    // The host persists its own deployed implementation. The client only materializes the view.
    public static CompatibilityManifest RecordManifest { get; } = Manifest with
    {
        ImplementationManifestHash = "InterfaceDB.TcpStore.Host:ExampleProfile:v1"
    };
    public static ITcpRecordProjection<IExampleProfile> Fields { get; } =
        new TcpRecordFields<IExampleProfile>("profile-v1", () => new ExampleProfile())
            .Editable(p => p.DisplayName).ReadOnly(p => p.Counter);
}

public sealed record ExampleClientConfiguration
{
    public bool ProfileRecordAccess { get; init; }
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 7444;
    public string TargetHost { get; init; } = "localhost";
    public string StoreAlias { get; init; } = "example-profiles";
    public string AccessTokenEnvironmentVariable { get; init; } = "IDB_USER_ACCESS_TOKEN";
    public string? ServerCaCertificatePath { get; init; }
    public bool DevelopmentCaWithoutRevocation { get; init; }
}
