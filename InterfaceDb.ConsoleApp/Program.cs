// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using InterfaceDB.Development.Samples.People.Options;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using ContractPerson = InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_0;
using PersonStorage = InterfaceDB.Development.Samples.People.Storage.Person.v1_0_0;

namespace InterfaceDB.Development.Samples.ConsoleApp;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        var personOptions = new PersonOptions
        {
            DataRoot = Path.Combine("Data")
        };
        var storagePolicy = StoragePolicy.Default with
        {
            MaxConcurrency = Environment.ProcessorCount
        };

        var services = new ServiceCollection();
        services.AddRepository<ContractPerson.IPerson>(
            personOptions,
            storagePolicy: storagePolicy);

        using var serviceProvider = services.BuildServiceProvider();
        var repository = serviceProvider.GetRequiredService<IRepository<ContractPerson.IPerson>>();
        var indexManager = serviceProvider.GetRequiredService<IIndexManager<ContractPerson.IPerson>>();

        await repository.InitializeAsync().ConfigureAwait(false);

        const int totalRecords = 500;
        Console.WriteLine($"Persisting IPerson records to {personOptions.DataRoot} ...");
        Console.WriteLine($"Sequential batch: {totalRecords}");
        Console.WriteLine($"Bulk batch:       {totalRecords}");
        Console.WriteLine($"Bulk concurrency: {storagePolicy.MaxConcurrency}");
        Console.WriteLine();

        var sequentialPersons = CreatePeople(totalRecords, seed: 100);
        var bulkPersons = CreatePeople(totalRecords, seed: 200);

        var stopwatch = Stopwatch.StartNew();
        foreach (var person in sequentialPersons)
        {
            await repository.SaveAsync(person).ConfigureAwait(false);
        }
        stopwatch.Stop();
        var sequentialElapsed = stopwatch.Elapsed;

        stopwatch.Restart();
        var savedBulkPersons = await repository.SaveManyAsync(bulkPersons).ConfigureAwait(false);
        stopwatch.Stop();
        var bulkElapsed = stopwatch.Elapsed;

        var speedup = bulkElapsed.TotalMilliseconds <= 0
            ? 0
            : sequentialElapsed.TotalMilliseconds / bulkElapsed.TotalMilliseconds;

        Console.WriteLine("Persist complete.");
        Console.WriteLine($"Sequential SaveAsync loop: {sequentialElapsed.TotalMilliseconds:N0} ms");
        Console.WriteLine($"SaveManyAsync bulk save:   {bulkElapsed.TotalMilliseconds:N0} ms");
        Console.WriteLine($"Observed speedup:          {speedup:N2}x");
        Console.WriteLine();
        Console.WriteLine("Running sample queries...\n");

        var firstStudent = await repository.QueryFirstAsync<PersonStorage.Student>(static _ => true).ConfigureAwait(false);
        if (firstStudent is not null)
        {
            Console.WriteLine($"First student: {firstStudent.Name} ({firstStudent.Age})");
        }

        var existing = await repository.ExistsAsync(savedBulkPersons[0]).ConfigureAwait(false);
        Console.WriteLine($"First person exists in repository: {existing}");

        Console.WriteLine("Enumerating up to 5 employees via index manager stream:");
        var count = 0;
        await foreach (var person in indexManager.QueryAsync<PersonStorage.Employee>(static _ => true))
        {
            Console.WriteLine($" - {person.Name} ({person.Age})");
            if (++count == 5)
            {
                break;
            }
        }

        Console.WriteLine("\nDone.");

        static List<ContractPerson.IPerson> CreatePeople(int count, int seed)
        {
            var random = new Random(seed);
            var firstNames = new[] { "Alex", "Jordan", "Taylor", "Casey", "Morgan", "Riley", "Sydney", "Robin" };
            var departments = new[] { "Engineering", "Finance", "Marketing", "Operations", "Research" };
            var courses = new[] { "Mathematics", "Physics", "Computer Science", "History", "Economics" };
            var persons = new List<ContractPerson.IPerson>(capacity: count);

            for (var i = 0; i < count; i++)
            {
                var name = $"{firstNames[random.Next(firstNames.Length)]} {firstNames[random.Next(firstNames.Length)]}";
                var age = random.Next(18, 60);

                ContractPerson.IPerson person = i % 2 == 0
                    ? new PersonStorage.Student(Guid.NewGuid(), name, age, courses[random.Next(courses.Length)])
                    : new PersonStorage.Employee(Guid.NewGuid(), name, age, departments[random.Next(departments.Length)]);

                persons.Add(person);
            }

            return persons;
        }
    }
}
