// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Development.Experiments.BlockStorage.Comparison;

[StorageScope(VersionTag = "1.0.0")]
[SearchIndex]
public interface IComparisonItem : IStoredContract<IComparisonItem>
{
    string Id { get; set; }
    string Name { get; set; }
    int Score { get; set; }
    byte[] Data { get; set; }
}

public sealed class ComparisonItem : IComparisonItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Score { get; set; }
    public byte[] Data { get; set; } = [];
    [IgnoreDataMember]
    public IObjectEnvelope<IComparisonItem>? Envelope { get; private set; }

    public static ComparisonItem Create(int i) => new()
    {
        Id = $"item-{i:D8}", Name = $"Name-{i % 100:D3}", Score = i,
        Data = Enumerable.Range(0, 128).Select(b => (byte)(b + i)).ToArray()
    };
}

public sealed class ComparisonConfig(string root, ContractRepositoryType repository, StoragePolicy policy,
    string databaseKey = "block-comparison") : IDbContractConfigDto<IComparisonItem>
{
    public string EnvelopeDICacheKey => databaseKey;
    public string ContractName => "BlockComparison";
    public string FileExtension => ".mpk";
    public string? ImplementationsPath => null;
    public string? ContractPath => null;
    public string? MigrationsPath => null;
    public string? DataRoot => root;
    public string? ActiveVersion => "1.0.0";
    public ContractRepositoryType RepositoryType => repository;
    public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
    public StoragePolicy? StoragePolicy => policy;
}

public sealed class ComparisonIdentity : IEnvelopeStorageIdentityFactory<IComparisonItem>
{
    public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
    public void InitEnvelope(IObjectEnvelope<IComparisonItem> envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
            envelope.InitializeStorageKey(envelope.ObjectInstance?.Id ?? throw new InvalidOperationException("Id is required."));
        envelope.Location ??= envelope.EnvelopeCacheKey;
    }
}

internal sealed class ComparisonFileIdentity(string root) : IEnvelopeStorageIdentityFactory<IComparisonItem>
{
    public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
    public void InitEnvelope(IObjectEnvelope<IComparisonItem> envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
            envelope.InitializeStorageKey(envelope.ObjectInstance!.Id);
        if (Path.GetFileName(envelope.EnvelopeCacheKey) != envelope.EnvelopeCacheKey)
            throw new InvalidDataException("Expected one synthetic file name.");
        envelope.Location ??= Path.Combine(root, "1.0.0", envelope.EnvelopeCacheKey + ".mpk");
    }
}
