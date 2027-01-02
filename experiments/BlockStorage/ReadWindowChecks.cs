// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Text.Json;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

internal static class ReadWindowChecks
{
    private const int Size = 2_048, Matches = 1_000;
    private sealed record Sample(string Name, string Cache, int Keys, double MedianMs, double P95Ms, double[] SamplesMs);

    internal static async Task Run(string path)
    {
        using var directory = new ScratchStoreDirectory(typed: true);
        var expected = Enumerable.Range(0, Size).Select(ComparisonItem.Create).ToDictionary(r => r.Id, StringComparer.Ordinal);
        var results = new List<Sample>();
        foreach (var mode in new[] { StorageObjectCacheMode.MetadataOnly, StorageObjectCacheMode.StrongObject, StorageObjectCacheMode.WeakObject })
        {
            var cases = new[]
            {
                new Variant("SegmentCore", mode, 0, 0, 0, 0),
                new Variant("Atlas", mode, 0, 0, 0, 0),
                new Variant("Blocks16K-256", mode, 16_384, 8 * 1024 * 1024, 32, 256),
                new Variant("Blocks16K", mode, 16_384, 8 * 1024 * 1024),
                new Variant("OrderedTree8K-256", mode, 8_192, 8 * 1024 * 1024, 32, 256),
                new Variant("OrderedTree8K", mode, 8_192, 8 * 1024 * 1024)
            };
            var providers = new List<ServiceProvider>();
            var repositories = new List<IRepository<IComparisonItem>>();
            try
            {
                foreach (var variant in cases)
                {
                    var location = Path.Combine(directory.FullName, $"{mode}-{variant.Name}");
                    await using (var setup = Benchmark.Open(location, variant))
                    {
                        var db = setup.GetRequiredService<IRepository<IComparisonItem>>();
                        await db.InitializeAsync();
                        for (var i = 0; i < Size; i += 256)
                            await db.SaveManyAsync(Enumerable.Range(i, 256).Select(ComparisonItem.Create));
                    }
                    var provider = Benchmark.Open(location, variant);
                    providers.Add(provider);
                    var repository = provider.GetRequiredService<IRepository<IComparisonItem>>();
                    repositories.Add(repository);
                    await repository.InitializeAsync();
                }
                var samples = cases.Select(_ => new List<double>()).ToArray();
                // Start at a different provider each round, then reverse the
                // sweep every six rounds. Every case occupies each position.
                for (var round = -12; round < 36; round++)
                {
                    var shift = round + 12;
                    for (var slot = 0; slot < cases.Length; slot++)
                    {
                        var i = (shift + (shift / cases.Length % 2 == 0 ? slot : cases.Length - slot)) % cases.Length;
                        var timer = Stopwatch.StartNew();
                        var list = new List<IComparisonItem>();
                        await foreach (var item in repositories[i].SearchManyAsync(r => r.Score >= 500 && r.Score < 1_500))
                            list.Add(item);
                        timer.Stop();
                        Benchmark.Validate(list, expected);
                        if (list.Count != Matches || list.Any(r => r.Score is < 500 or >= 1_500) ||
                            list.Select(r => r.Id).Distinct().Count() != Matches) throw new InvalidDataException("Window membership mismatch.");
                        if (round >= 0) samples[i].Add(timer.Elapsed.TotalMilliseconds);
                    }
                }
                for (var i = 0; i < cases.Length; i++)
                {
                    var times = samples[i].Order().ToArray();
                    var mid = times.Length / 2;
                    results.Add(new(cases[i].Name, mode.ToString(), cases[i].IndexedReadKeys,
                        (times[mid - 1] + times[mid]) / 2, times[(int)Math.Ceiling(0.95 * times.Length) - 1], samples[i].ToArray()));
                }
            }
            finally { foreach (var provider in providers) await provider.DisposeAsync(); }
        }
        var file = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            Records = Size, Matches, Warmups = 12, Repetitions = 36,
            Method = "Rotating and reversing six-provider order per cache mode, full-object validated indexed range. No GC suppression. Keys=0 for reference providers with their native limits.",
            Results = results
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
