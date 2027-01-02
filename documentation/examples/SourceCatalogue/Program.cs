// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.SourceCatalogue;

public static class Program
{
    public static async Task Main()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ITextEmbeddingProvider>("catalogue", new DemoModel());
        services.ConfigurePagination<IProduct>("catalogue", p =>
            p.Index(x => x.Description, SearchIndexMode.Vector).Prefer<NativeIndexStrategy>());
        services.AddMemoryRepository<IProduct>("catalogue");
        await using var provider = services.BuildServiceProvider();
        var products = provider.GetRequiredKeyedService<IRepository<IProduct>>("catalogue");
        await products.InitializeAsync();

        IProduct laptop = await products.SaveAsync(new Product("A", "Travel laptop", 900));
        laptop.Price = 850;
        var result = await laptop.PersistChangesAsync();
        if (result.Exception is { } error) throw new InvalidOperationException("Save failed.", error);
        laptop = result.Entity;
        laptop.Price = 1;
        laptop = await laptop.RejectChangesAsync();
        var clean = await laptop.PersistChangesAsync();
        Check(result.WasStored && !laptop.IsChanged && clean.WasSkipped && laptop.Price == 850);
        Console.WriteLine($"A costs {laptop.Price}. Clean save skipped = {clean.WasSkipped}");

        await products.SaveManyAsync([
            new Product("B", "Gaming notebook", 1200) { Note = "Display model" },
            new Product("C", "Gaming desktop", 1500),
            new Product("D", "Gaming console", 350),
            new Product("E", "Laptop stand", 50) { Category = "Accessories" },
            new Product("F", "Gaming laptop", 30_000)
        ]);

        var candidates = products.QueryManyAsync(p => p.Category == "Electronics" && p.Price < 25_000);
        var display = await candidates.Where(p => p.Note == "Display model").SingleAsync();
        Check(display.Code == "B");
        Console.WriteLine($"Display model = {display.Code}");

        var request = new MultiIndexQuery<IProduct>()
            .Where(p => p.Category == "Electronics" && p.Price < 25_000)
            .Exact(p => p.Description, "Gaming notebook")
            .FullText(p => p.Description, "gaming")
            .Vector(p => p.Description, "portable computer", nearest: 2);
        var hits = await products.SearchIndexesAsync(request).ToGroupsAsync();
        var textOnly = hits.ToSingleCollection(include: SearchIndexMode.FullText);
        var byCode = hits.ToDictionary(p => p.Code);
        Check(byCode.Count == 4 && hits.Exact.Count == 1 && textOnly.Count == 3 && hits.Vector.Count == 2);
        Check(ReferenceEquals(byCode["B"], hits.Exact.Single().Entity));
        Console.WriteLine($"Combined = {byCode.Count}, exact = {hits.Exact.Count}, words = {textOnly.Count}, vector = {hits.Vector.Count}");
        Console.WriteLine($"Nearest = {string.Join(", ", hits.Vector.Select(hit => hit.Entity.Code))}");

        await ReadPages(products);
        await ConfigurePages(products);
    }

    private static async Task ReadPages(IRepository<IProduct> products)
    {
        Expression<Func<IProduct, bool>> eligible =
            p => p.Category == "Electronics" && p.Price < 25_000;
        var cheapest = await products.QueryPageAsync(eligible, pageSize: 2,
            order: QueryOrder<IProduct>.By(p => p.Price).ThenBy(p => p.Code));
        Check(cheapest.HasMore && Codes(cheapest.Items) == "D, A");
        Console.WriteLine($"Cheapest = {Codes(cheapest.Items)}");

        IPage<IProduct> both = await products.QueryPageAsync(filter: eligible,
            match: p => p.Description.SimilarTo("portable computer", 2) && p.Description.FullText("gaming"));
        Check(both.Items.Single().Code == "B" && both.Evidence.Single().Matches.Count == 2);
        Check(both.Evidence.Single().Matches[0].NativeRank == 2);
        Console.WriteLine($"Both searches = {both.Items.Single().Code}");

        Expression<Func<IProduct, bool>>[] searches = [
            p => p.Description.SimilarTo("portable computer", 2),
            p => p.Description.FullText("gaming")
        ];
        var order = QueryOrder<IProduct>.By(p => p.Code);
        string? next = null;
        int number = 0;
        do
        {
            IMultiIndexPage<IProduct> page = await products.QueryPageAsync(
                filter: eligible, branches: searches, order: order, pageSize: 2, continuation: next);
            number++;
            Check(number <= 2 && Codes(page.Combined) == (number == 1 ? "A, B" : "C, D"));
            Check(page.Diagnostics.QueryEmbeddingCalls == (number == 1 ? 1 : 0));
            Check(page.FullText.Count == number && page.Vector.Count == (number == 1 ? 2 : 0));
            if (number == 1)
            {
                var wordHits = page.ToSingleCollection(exclude: SearchIndexMode.Vector);
                var byCode = page.ToDictionary(p => p.Code);
                var notebook = wordHits.Single();
                Check(ReferenceEquals(notebook, page.Vector[1]) && ReferenceEquals(notebook, byCode["B"]));
                notebook.Note = "Reserved";
                Check(page.Vector[1].IsChanged && page.Vector[1].Note == "Reserved");
                var reloaded = await notebook.RejectChangesAsync();
                Check(!reloaded.IsChanged && reloaded.Note == "Display model");
            }
            Console.WriteLine($"Page {number} = {Codes(page.Combined)}, words = {page.FullText.Count}, vector = {page.Vector.Count}");
            next = page.NextToken;
        }
        while (next is not null);
        Check(number == 2);

        static string Codes(IEnumerable<IProduct> rows) => string.Join(", ", rows.Select(p => p.Code));
    }

    private static async Task ConfigurePages(IRepository<IProduct> products)
    {
        var order = QueryOrder<IProduct>.By(p => p.Code);
        var third = await products.QueryPageAsync(pageSize: 2, pageNumber: 3, order: order);
        Check(third.Diagnostics.Traversal == PageTraversal.Positional && third.Items[0].Code == "E");
        Check(third.PreviousToken is not null && !third.HasMore);

        // An explicit example of five independent choices. The automatic planner is a good
        // starting point for production, especially when a single selective posting suffices.
        ValueTask<IMultiIndexPage<IProduct>> Search(string? token = null, int? number = null) =>
            products.QueryPageAsync(
                filter: p => p.Category.StartsWith("Elec", StringComparison.Ordinal) && p.Price < 25_000,
                branches: [
                    p => p.Code == "C",
                    p => p.Description.FullText("gaming"),
                    p => p.Description.SimilarTo("portable computer", 2)
                ],
                order: order, pageSize: 2, continuation: token, pageNumber: number,
                pagination: p =>
                {
                    p.Index(x => x.Category, SearchIndexMode.Prefix).Use<OrderedSeekStrategy>();
                    p.Index(x => x.Price, SearchIndexMode.Range).Use<PositionalStrategy>();
                    p.Index(x => x.Code, SearchIndexMode.Exact).Use<RetainedResultStrategy>();
                    p.Index(x => x.Description, SearchIndexMode.FullText).Use<RetainedResultStrategy>();
                    // The vector preference comes from DI. This choice controls the final page.
                    p.CombinedResults().Use<RetainedResultStrategy>();
                });

        var first = await Search();
        Check(first.Diagnostics.IndexStrategies.Count == 5);
        Check(first.Diagnostics.IndexStrategies.Single(x => x.Mode == SearchIndexMode.Vector).FellBack);
        Check(first.Items[0].Code == "A" && first.Items[1].Code == "B" && first.NextToken is not null);
        var second = await Search(first.NextToken, number: 2);
        Check(second.Exact.Single().Code == "C" && second.Items[1].Code == "D");
        Check(!second.HasMore && second.PreviousToken is not null && second.Diagnostics.DistanceEvaluations == 0);
        var back = await Search(second.PreviousToken);
        Check(back.Items[0].Code == "A" && back.Items[1].Code == "B" && back.Diagnostics.QueryEmbeddingCalls == 0);
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Unexpected catalogue result.");
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IProduct : IStoredContract<IProduct>
{
    [SearchIndex(SearchIndexMode.Exact)] string Code { get; set; }
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Prefix)] string Category { get; set; }
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Range)] int Price { get; set; }
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.FullText | SearchIndexMode.Vector)]
    string Description { get; set; }
    string? Note { get; set; }
}

[TrackedObject]
public sealed partial class Product : IProduct
{
    public Product() { }
    public Product(string code, string description, int price)
        => (Code, Description, Price) = (code, description, price);

    [TrackedProperty] public partial string Code { get; set; } = "";
    [TrackedProperty] public partial string Category { get; set; } = "Electronics";
    [TrackedProperty] public partial int Price { get; set; }
    [TrackedProperty] public partial string Description { get; set; } = "";
    [TrackedProperty] public partial string? Note { get; set; }
    public IObjectEnvelope<IProduct>? Envelope { get; private set; }
}

// Fixed coordinates make the example reproducible. Supply a real model for relevance.
public sealed class DemoModel : ITextEmbeddingProvider
{
    public EmbeddingModel Model { get; } = new("catalogue-demo", "1", 2, VectorMetric.CosineSimilarity);
    public ReadOnlyMemory<float> Embed(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return text switch
        {
            "portable computer" or "Travel laptop" or "Laptop stand" or "Gaming laptop" => new float[] { 1, 0 },
            "Gaming notebook" => new float[] { 0.9f, 0.1f },
            "Gaming desktop" => new float[] { 0.5f, 0.5f },
            _ => new float[] { 0, 1 }
        };
    }
}
