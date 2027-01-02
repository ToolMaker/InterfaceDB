// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class FileConcurrentDeleteTests
{
    [TestMethod]
    [DataRow(0, false)] [DataRow(1, false)] [DataRow(2, false)] [DataRow(0, true)]
    public async Task CommittedDeleteBetweenCatalogLookupAndFileOpen_IsAbsent(int readMode, bool unrelatedMissingFile)
    {
        var root = Path.Combine(Path.GetTempPath(), "InterfaceDBConcurrentDelete", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var gate = new ReadGate { UnrelatedMissingFile = unrelatedMissingFile };
            var services = new ServiceCollection();
            services.AddFileRepository<IRecord>(new Config(root), storagePolicy: StoragePolicy.Default with
            { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly, WatchStorageChanges = false, HydrateOnInitialize = false });
            var descriptor = services.Single(item => item.IsKeyedService && Equals(item.ServiceKey, "delete-race")
                && item.ServiceType == typeof(IObjectReader<IRecord>));
            services[services.IndexOf(descriptor)] = new ServiceDescriptor(typeof(IObjectReader<IRecord>), "delete-race",
                (sp, key) => new PausedReader((IObjectReader<IRecord>)descriptor.KeyedImplementationFactory!(sp, key), gate), descriptor.Lifetime);
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IRepository<IRecord>>();
            var removed = await repository.SaveAsync(new Record { Id = "remove" });
            var kept = await repository.SaveAsync(new Record { Id = "keep" });
            gate.Key = removed.Envelope!.EnvelopeCacheKey;
            var envelopes = provider.GetRequiredService<IEnvelopeRepository<IRecord>>();
            var read = Read();
            try
            {
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.IsTrue(await repository.DeleteAsync(removed));
            }
            finally { gate.Release.TrySetResult(); }
            if (unrelatedMissingFile)
            {
                var error = await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.AreEqual("dependency.dll", error.FileName);
                return;
            }
            var values = await read.WaitAsync(TimeSpan.FromSeconds(10));
            CollectionAssert.AreEqual(readMode == 1 ? Array.Empty<string>() : new[] { "keep" }, values);

            async Task<string[]> Read()
            {
                if (readMode == 1)
                {
                    var found = await envelopes.GetPhysicalAsync(gate.Key);
                    return found is null ? [] : [found.ObjectInstance!.Id];
                }
                if (readMode == 2)
                {
                    var batch = await ((IBatchedEnvelopeRepository<IRecord>)envelopes).GetPhysicalManyAsync([gate.Key!, kept.Envelope!.EnvelopeCacheKey]);
                    return batch.Select(item => item.ObjectInstance!.Id).ToArray();
                }
                var result = new List<string>();
                await foreach (var record in repository.QueryManyAsync(_ => true)) result.Add(record.Id);
                return result.Order(StringComparer.Ordinal).ToArray();
            }
        }
        finally
        {
            var boundary = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "InterfaceDBConcurrentDelete")) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(root).StartsWith(boundary, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    [DataRow(StorageObjectCacheMode.MetadataOnly)]
    [DataRow(StorageObjectCacheMode.StrongObject)]
    [DataRow(StorageObjectCacheMode.WeakObject)]
    public async Task FileReadBeforePublicationUsesThePreviousRevision(StorageObjectCacheMode mode)
    {
        var parent = Path.Combine(Path.GetTempPath(), "InterfaceDBConcurrentDelete");
        var root = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N")));
        try
        {
            var publication = new PublicationGap(hideDestination: false);
            var services = new ServiceCollection();
            services.AddSingleton<IFilePublication>(publication);
            services.AddFileRepository<IRecord>(new Config(root.FullName), storagePolicy: StoragePolicy.Default with
            {
                DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = mode,
                WatchStorageChanges = false, HydrateOnInitialize = false
            });
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IRepository<IRecord>>();
            var row = await repository.SaveAsync(new Record { Id = "before" });
            var key = row.Envelope!.EnvelopeCacheKey;
            var revision = row.Envelope.RevisionTimestampUtcMicroseconds;
            publication.Destination = row.Envelope.Location;
            row.Id = "after";
            var pending = Task.Run(async () => await repository.SaveAsync(row));
            var timeout = TimeSpan.FromSeconds(8);
            try
            {
                await publication.InProgress.Task.WaitAsync(timeout);
                var previous = await repository.QueryFirstByStorageKeyAsync(key).AsTask().WaitAsync(timeout);
                Assert.AreEqual("before", previous!.Id);
                Assert.AreEqual(revision, previous.Envelope!.RevisionTimestampUtcMicroseconds);
                Assert.IsFalse(pending.IsCompleted);
            }
            finally
            {
                publication.Resume.TrySetResult();
                await pending.WaitAsync(timeout);
            }
            var current = await repository.QueryFirstByStorageKeyAsync(key);
            Assert.AreEqual("after", current!.Id);
            Assert.IsGreaterThan(revision, current.Envelope!.RevisionTimestampUtcMicroseconds);
        }
        finally
        {
            if (root.Parent?.FullName != Path.GetFullPath(parent) || root.LinkTarget is not null
                || root.Parent.LinkTarget is not null) throw new InvalidOperationException();
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task ReplacementBetweenLookupAndOpenWaitsOnlyForThatKey()
    {
        var root = Path.Combine(Path.GetTempPath(), "InterfaceDBConcurrentDelete", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var gap = new PublicationGap();
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<IFilePublication>(gap);
            services.AddFileRepository<IRecord>(new Config(root), storagePolicy: StoragePolicy.Default with
            {
                DurabilityMode = StorageDurabilityMode.Durable, ObjectCacheMode = StorageObjectCacheMode.MetadataOnly,
                WatchStorageChanges = false, HydrateOnInitialize = false
            });
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IRepository<IRecord>>();
            var item = await repository.SaveAsync(new Record { Id = "before" });
            var other = await repository.SaveAsync(new Record { Id = "other" });
            var key = item.Envelope!.EnvelopeCacheKey;
            gap.Destination = item.Envelope.Location;
            item.Id = "after";
            var writer = Task.Run(async () => await repository.SaveAsync(item));
            var timeout = TimeSpan.FromSeconds(10);
            Task<IRecord?> reader;
            try
            {
                await gap.InProgress.Task.WaitAsync(timeout);
                reader = repository.QueryFirstByStorageKeyAsync(key).AsTask();
                Assert.IsFalse(reader.IsCompleted, "An overlapping replacement must not look like a delete.");
                using var stop = new CancellationTokenSource();
                var cancelled = repository.QueryFirstByStorageKeyAsync(key, stop.Token).AsTask();
                stop.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(timeout));
                var neighbor = await repository.QueryFirstByStorageKeyAsync(other.Envelope!.EnvelopeCacheKey).AsTask().WaitAsync(timeout);
                Assert.AreEqual("other", neighbor!.Id);
                Assert.IsFalse(reader.IsCompleted);
            }
            finally
            {
                gap.Resume.TrySetResult();
                await writer.WaitAsync(timeout);
            }
            var value = await reader.WaitAsync(timeout);
            Assert.AreEqual("after", value!.Id);
            Assert.AreEqual(writer.Result.Envelope!.RevisionTimestampUtcMicroseconds, value.Envelope!.RevisionTimestampUtcMicroseconds);
            Assert.AreEqual(1, gap.Replacements);
        }
        finally
        {
            var parent = Path.Combine(Path.GetTempPath(), "InterfaceDBConcurrentDelete");
            var directory = new DirectoryInfo(root);
            if (directory.Parent?.FullName != Path.GetFullPath(parent) || directory.LinkTarget is not null
                || directory.Parent.LinkTarget is not null) throw new InvalidOperationException();
            directory.Delete(true);
        }
    }

    // Simulate the transient missing destination observed by an overlapping Windows open.
    // The real repository owns the normal per-key writer lease throughout this interval.
    private sealed class PublicationGap(bool hideDestination = true) : IFilePublication
    {
        private readonly IFilePublication _inner = new InterfaceDB.Engine.Storage.Files.PlatformFilePublication();
        public string? Destination;
        public int Replacements;
        public TaskCompletionSource InProgress { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void EnsureDirectory(string path) => _inner.EnsureDirectory(path);
        public void FlushDirectory(string path) => _inner.FlushDirectory(path);
        public void Delete(string path) => _inner.Delete(path);
        public void Replace(string stagedPath, string destinationPath)
        {
            if (destinationPath == Destination)
            {
                Replacements++;
                if (hideDestination) File.Move(destinationPath, destinationPath + ".original");
                InProgress.TrySetResult();
                Resume.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            }
            _inner.Replace(stagedPath, destinationPath);
        }
    }

    private sealed class ReadGate
    {
        public string? Key;
        public bool UnrelatedMissingFile;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class PausedReader(IObjectReader<IRecord> inner, ReadGate gate) : IIsolatedObjectReader<IRecord>
    {
        public async Task<IRecord> ReadAsync(FileInfo file, CancellationToken cancellationToken = default)
        {
            if (Path.GetFileNameWithoutExtension(file.Name) == gate.Key)
            {
                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(cancellationToken);
                if (gate.UnrelatedMissingFile) throw new FileNotFoundException("Missing serializer dependency", "dependency.dll");
            }
            return await inner.ReadAsync(file, cancellationToken);
        }
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IRecord : IStoredContract<IRecord> { string Id { get; set; } }
    public sealed class Record : IRecord
    {
        public string Id { get; set; } = "";
        [IgnoreDataMember] public IObjectEnvelope<IRecord>? Envelope { get; set; }
    }
    private sealed class Config(string root) : IDbContractConfigDto<IRecord>
    {
        public string EnvelopeDICacheKey => "delete-race";
        public string ContractName => "DeleteRace";
        public string FileExtension => ".mpk";
        public string? DataRoot => root;
        public string? ActiveVersion => "1.0.0";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;
        public StoragePolicy? StoragePolicy => null;
    }
}
