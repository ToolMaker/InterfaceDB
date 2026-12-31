using System;
using System.IO;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;

namespace InterfaceDB.Development.Samples.People.Options;

public sealed class PersonOptions : IDbContractConfigDto<InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_0.IPerson>
{
    public string EnvelopeDICacheKey { get; set; } = "Person";
    public string ContractName { get; set; } = "Person";
    public string? ImplementationsPath { get; set; } = @"..\..\..\..\IdbDemoStorage\Storage\Person";
    public string? ContractPath { get; set; } = @"..\..\..\..\IdbDemoStorage\Contracts\Person";
    public string? MigrationsPath { get; set; } = @"..\..\..\..\IdbDemoStorage\Migrations\Person";
    public string FileExtension { get; set; } = ".mpk";
    public string? DataRoot { get; set; } = "Data";
    public string? ActiveVersion { get; set; } = "1.0.0";
    public ContractRepositoryType RepositoryType { get; set; } = ContractRepositoryType.FileSystem;
    public StorageObjectCardinality ObjectCardinality { get; set; } = StorageObjectCardinality.Multiple;
    public StoragePolicy? StoragePolicy { get; set; } =
        StoragePolicy.Default with { MaxConcurrency = Environment.ProcessorCount };
}
