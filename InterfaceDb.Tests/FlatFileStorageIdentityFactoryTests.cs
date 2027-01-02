// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class FlatFileStorageIdentityFactoryTests
{
    [TestMethod]
    public void EnvelopeIdentity_OnlyANewUnassignedEnvelopeCanReceiveAKey()
    {
        IObjectEnvelope<TestStoredContract> envelope = CreateEnvelope("customer");
        IEnvelopeIdentity identity = envelope;
        Assert.AreSame(envelope, identity);
        Assert.IsNull(typeof(IEnvelopeIdentity).GetProperty(nameof(identity.RecordId))!.SetMethod);
        Assert.IsNull(typeof(IEnvelopeIdentity).GetProperty(nameof(identity.Revision))!.SetMethod);
        Assert.IsNull(typeof(IObjectEnvelope<TestStoredContract>).GetProperty(nameof(envelope.EnvelopeCacheKey))!.GetSetMethod());
        Assert.IsNull(typeof(IObjectEnvelope<TestStoredContract>).GetProperty(nameof(envelope.RevisionTimestampUtcMicroseconds))!.GetSetMethod());
        Assert.ThrowsExactly<ArgumentException>(() => envelope.InitializeStorageKey(" "));
        envelope.InitializeStorageKey("order-6");
        envelope.InitializeStorageKey("order-6");
        Assert.ThrowsExactly<InvalidOperationException>(() => envelope.InitializeStorageKey("order-5"));
        Assert.AreEqual("order-6", identity.RecordId);
        Assert.AreEqual(0L, identity.Revision);
        IObjectEnvelope<TestStoredContract> committed = new FileObjectEnvelope<TestStoredContract>
            { EnvelopeCacheKey = "", VersionTag = "1", RevisionTimestampUtcMicroseconds = 15 };
        Assert.ThrowsExactly<InvalidOperationException>(() => committed.InitializeStorageKey("order-5"));
    }

    [TestMethod]
    public void InitEnvelope_WhenKeyIsAlreadyValid_ReusesFormattedKey()
    {
        const string key = "customer-000001";
        var envelope = CreateEnvelope(key);
        var factory = CreateFactory();

        factory.InitEnvelope(envelope);

        Assert.AreSame(key, envelope.EnvelopeCacheKey);
    }

    [TestMethod]
    public void InitEnvelope_WhenKeyContainsInvalidFileNameCharacter_ReplacesIt()
    {
        var invalid = Path.GetInvalidFileNameChars()[0];
        var envelope = CreateEnvelope($"customer{invalid}000001");
        var factory = CreateFactory();

        factory.InitEnvelope(envelope);

        Assert.AreEqual("customer_000001", envelope.EnvelopeCacheKey);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void InitEnvelope_WhenEnvelopeCacheKeyIsBlank_AssignsProviderIdentity(string? cacheKey)
    {
        var envelope = CreateEnvelope("customer-000002", cacheKey!);
        envelope.Location = null;
        var factory = CreateFactory();

        factory.InitEnvelope(envelope);

        Assert.AreEqual("customer-000002", envelope.EnvelopeCacheKey);
        Assert.AreEqual(
            Path.Combine("identity-tests", "1.0.0", "customer-000002.mpk"),
            envelope.Location);
    }

    private static FlatFileStorageIdentityFactory<TestStoredContract, string> CreateFactory()
        => new(new TestContractConfig(), new TestKeyFactory());

    private static FileObjectEnvelope<TestStoredContract> CreateEnvelope(string key, string cacheKey = "")
        => new()
        {
            EnvelopeCacheKey = cacheKey,
            VersionTag = "1.0.0",
            ObjectInstance = new TestStoredContract(key),
            Location = "already-resolved"
        };

    private sealed record TestStoredContract(string Key) : IStoredContract<TestStoredContract>
    {
        public IObjectEnvelope<TestStoredContract>? Envelope => null;
    }

    private sealed class TestKeyFactory : IEnvelopeKeyFactory<TestStoredContract, string>
    {
        public string CreateKey(TestStoredContract instance) => instance.Key;
    }

    private sealed class TestContractConfig : IDbContractConfigDto<TestStoredContract>
    {
        public string EnvelopeDICacheKey => "identity-tests";
        public string ContractName => "IdentityTests";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => "identity-tests";
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.FileSystem;
        public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Multiple;
        public StoragePolicy? StoragePolicy => null;
    }
}
