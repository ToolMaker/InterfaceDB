// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Relationships;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var parent = OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath();
        var root = Path.Combine(parent, "InterfaceDB-Relationships-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var services = new ServiceCollection();
            services.AddSegmentCoreRepository<IInvoice>(
                new Store<IInvoice>(root, "invoices", ContractRepositoryType.SegmentCore));
            services.AddAtlasCoreRepository<ICustomer>(
                new Store<ICustomer>(root, "people", ContractRepositoryType.AtlasCore));
            services.AddScoped<InvoiceReport>();

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            await using var scope = provider.CreateAsyncScope();
            var invoices = scope.ServiceProvider.GetRequiredKeyedService<IRepository<IInvoice>>("invoices");
            var people = scope.ServiceProvider.GetRequiredKeyedService<IRepository<ICustomer>>("people");
            var report = scope.ServiceProvider.GetRequiredService<InvoiceReport>();

            var buyer = await people.SaveAsync(new Customer { Id = 7, Region = "Gauteng" });
            var invoice = await invoices.SaveAsync(new Invoice
            {
                Number = 42, Open = true, AtPurchase = new Customer { Id = 7, Region = "Gauteng" }
            });
            var revision = invoice.Envelope!.RevisionTimestampUtcMicroseconds;
            await invoices.SaveAsync(new Invoice { Number = 43, Open = true, AtPurchase = null });

            await report.PrintAsync("Gauteng");
            buyer.Region = "Western Cape";
            buyer = await people.SaveAsync(buyer);
            await report.PrintAsync("Western Cape");
            if (await report.AnyAsync("Gauteng")) throw new InvalidOperationException("Unexpected old match.");

            await people.DeleteAsync(buyer);
            var original = await invoices.QueryAsync(i => i.Number == 42);
            if (await report.AnyAsync("Western Cape") || original?.AtPurchase?.Region != "Gauteng"
                || original.Envelope!.RevisionTimestampUtcMicroseconds != revision)
                throw new InvalidOperationException("The invoice and customer must remain independent.");
            Console.WriteLine("Customer deleted. Invoice 42 still has its original region and revision.");
        }
        finally
        {
            // This run owns only the fresh directory above. Do not follow filesystem links.
            var basePath = Path.GetFullPath(parent);
            if (!Path.GetDirectoryName(root)!.Equals(Path.TrimEndingDirectorySeparator(basePath), StringComparison.Ordinal)
                || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected sample root.");
            RemoveSampleData(root);
        }

        static void RemoveSampleData(string path)
        {
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unexpected link in the sample directory.");
                if (entry is DirectoryInfo folder) RemoveSampleData(folder.FullName);
                else entry.Delete();
            }
            Directory.Delete(path);
        }
    }
}

internal sealed class InvoiceReport([FromKeyedServices("buyer")] IRelationship<IInvoice, ICustomer, int> buyers)
{
    public async Task PrintAsync(string region)
    {
        var matches = from i in buyers.Source
                      where i.Open
                      join c in buyers.Target.Where(c => c.Region == region)
                          on i.AtPurchase!.Id equals c.Id
                      select new { i.Number, Original = i.AtPurchase!.Region, Current = c.Region };

        var row = await matches.SingleAsync();
        var plan = await buyers.ExplainAsync(i => i.Open, c => c.Region == region);
        Console.WriteLine($"Invoice {row.Number} · at purchase {row.Original} · today {row.Current} · {plan.Strategy}");
    }

    public async Task<bool> AnyAsync(string region)
        => await buyers.WhereRelatedAsync(i => i.Open, c => c.Region == region).AnyAsync();
}

[StorageScope(VersionTag = "1.0.0")]
public interface IInvoice : IStoredContract<IInvoice>
{
    [SearchIndex] int Number { get; set; }
    [SearchIndex] bool Open { get; set; }
    [StorageRelationship(nameof(ICustomer.Id), Name = "buyer")]
    ICustomer? AtPurchase { get; set; }
}

[StorageScope(VersionTag = "1.0.0")]
public interface ICustomer : IStoredContract<ICustomer>
{
    [SearchIndex(SearchIndexMode.Exact)] int Id { get; set; }
    [SearchIndex(SearchIndexMode.Exact)] string Region { get; set; }
}

public sealed partial class Invoice : IInvoice
{
    public int Number { get; set; }
    public bool Open { get; set; }
    // The stored snapshot has one concrete shape. Relationship queries still bind to the contract.
    public Customer? AtPurchase { get; set; }
    ICustomer? IInvoice.AtPurchase
    {
        get => AtPurchase;
        set => AtPurchase = value is null ? null : new Customer { Id = value.Id, Region = value.Region };
    }
    [IgnoreDataMember] public IObjectEnvelope<IInvoice>? Envelope { get; private set; }
}

public sealed partial class Customer : ICustomer
{
    public int Id { get; set; }
    public string Region { get; set; } = "";
    [IgnoreDataMember] public IObjectEnvelope<ICustomer>? Envelope { get; private set; }
}

internal sealed class Store<T>(string root, string alias, ContractRepositoryType provider)
    : IDbContractConfigDto<T> where T : class, IStoredContract<T>
{
    public string EnvelopeDICacheKey => alias;
    public string ContractName => typeof(T).Name;
    public string FileExtension => ".mpk";
    public string DataRoot => Path.Combine(root, alias);
    public string ActiveVersion => "1.0.0";
    public ContractRepositoryType RepositoryType => provider;
    public StoragePolicy StoragePolicy => StoragePolicy.Default;
    public string? ImplementationsPath => null;
    public string? ContractPath => null;
    public string? MigrationsPath => null;
}
