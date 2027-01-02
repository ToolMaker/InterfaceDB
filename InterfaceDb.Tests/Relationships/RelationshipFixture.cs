// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Embedded;
using InterfaceDB.Repositories.Relationships;
using global::MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Relationships;

internal sealed class RelationshipFixture : IDisposable
{
    private static readonly string Scratch = Path.GetFullPath(Path.Combine(
        OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath(), "InterfaceDBRelationshipTests"));
    private readonly string _root = Path.Combine(Scratch, Guid.NewGuid().ToString("N"));

    internal ServiceCollection Services { get; } = new();

    internal string Journal(string alias) => Path.Combine(_root, "journals", alias);

    internal void ResetRegistrations() => Services.Clear();

    internal void Add<T>(string alias, bool file = false, StoragePolicy? policy = null, string? directory = null)
        where T : class, IStoredContract<T>
    {
        var config = new Config<T>(_root, alias, directory ?? alias, file, policy ?? StoragePolicy.Default with
        {
            RaiseNotifications = false, WatchStorageChanges = false, HydrateOnInitialize = false
        });
        Directory.CreateDirectory(config.DataRoot);
        if (file) Services.AddRepository<T>(config);
        else Services.AddSegmentCoreRepository<T>(config, new SegmentCoreRepositoryOptions { EnableBackgroundMaintenance = false });
    }

    internal ServiceProvider Build() => Services.BuildServiceProvider(new ServiceProviderOptions
        { ValidateScopes = true, ValidateOnBuild = true });

    internal ServiceProvider Orders(bool fileSource = false, bool fileTarget = false,
        RelationshipOptions? options = null, StoragePolicy? policy = null)
    {
        Add<IOrder>("orders", fileSource, policy);
        Add<ICustomer>("customers", fileTarget, policy);
        Services.AddRelationship<IOrder, ICustomer, int?>("buyer", "orders", "customers", o => o.CustomerId, c => c.Id, options);
        return Build();
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        if (Path.GetDirectoryName(Path.GetFullPath(_root)) != Scratch
            || (File.GetAttributes(Scratch) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected relationship test folder.");
        Directory.Delete(_root, recursive: true);
    }

    private sealed class Config<T>(string root, string name, string directory, bool file, StoragePolicy policy)
        : IDbContractConfigDto<T> where T : class, IStoredContract<T>
    {
        public string EnvelopeDICacheKey => name;
        public string ContractName => typeof(T).Name;
        public string FileExtension => ".dat";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string DataRoot { get; } = Path.Combine(root, directory);
        public string ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => file ? ContractRepositoryType.FileSystem : ContractRepositoryType.SegmentCore;
        public StoragePolicy StoragePolicy => policy;
    }
}

internal static class RelationshipTestServices
{
    internal static IRepository<T> Repo<T>(this IServiceProvider provider, string key) where T : class, IStoredContract<T>
        => provider.GetRequiredKeyedService<IRepository<T>>(key);

    internal static IRelationship<IOrder, ICustomer, int?> Buyer(this IServiceScope scope)
        => scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IOrder, ICustomer, int?>>("buyer");
}

[StorageScope(VersionTag = "1.0.0")]
public interface IOrder : IStoredContract<IOrder>
{
    [SearchIndex] int Id { get; set; }
    [SearchIndex(SearchIndexMode.Exact)] int? CustomerId { get; set; }
    [SearchIndex] int State { get; set; }
    string Code { get; set; }
}

[MessagePackObject(true)]
public sealed partial class Order : IOrder
{
    public int Id { get; set; }
    public int? CustomerId { get; set; }
    public int State { get; set; }
    public string Code { get; set; } = "";
    [IgnoreMember] public IObjectEnvelope<IOrder>? Envelope { get; private set; }
}

[MessagePackObject, UnionTag<Customer>(0)]
[StorageScope(VersionTag = "1.0.0")]
public interface ICustomer : IStoredContract<ICustomer>
{
    [SearchIndex(SearchIndexMode.Exact)] int Id { get; set; }
    [SearchIndex] int Region { get; set; }
    [SearchIndex] string Name { get; set; }
}

[MessagePackObject(true)]
public sealed partial class Customer : ICustomer
{
    public int Id { get; set; }
    public int Region { get; set; }
    public string Name { get; set; } = "";
    [IgnoreMember] public IObjectEnvelope<ICustomer>? Envelope { get; private set; }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IInvoice : IStoredContract<IInvoice>
{
    int Number { get; set; }
    ICustomer? Client { get; set; }
}

[MessagePackObject(true)]
public sealed partial class Invoice : IInvoice
{
    public int Number { get; set; }
    public ICustomer? Client { get; set; }
    [IgnoreMember] public IObjectEnvelope<IInvoice>? Envelope { get; private set; }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IContractor : ICustomer, IStoredContract<IContractor>
{
    int Department { get; set; }
}

[MessagePackObject(true)]
public sealed partial class Contractor : IContractor
{
    public int Id { get; set; }
    public int Region { get; set; }
    public string Name { get; set; } = "";
    public int Department { get; set; }
    [IgnoreMember] public IObjectEnvelope<ICustomer>? Envelope { get; private set; }
    [IgnoreMember] public IObjectEnvelope<IContractor>? ContractorEnvelope { get; private set; }
    IObjectEnvelope<IContractor>? IStoredContract<IContractor>.Envelope => ContractorEnvelope;
}
