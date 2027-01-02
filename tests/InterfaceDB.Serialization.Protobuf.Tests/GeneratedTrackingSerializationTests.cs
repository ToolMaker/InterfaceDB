// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;
using global::MessagePack;
using global::ProtoBuf;

namespace InterfaceDB.Development.Tests.Serialization.Protobuf;

[TestClass]
public sealed partial class GeneratedTrackingSerializationTests
{
    [StorageScope(VersionTag = "1.0.0")]
    public interface IProduct : IStoredContract<IProduct>
    {
        int Quantity { get; set; }
    }

    [TrackedObject]
    [MessagePackObject(keyAsPropertyName: true, AllowPrivate = true)]
    [ProtoContract(ImplicitFields = ImplicitFields.AllFields)]
    public sealed partial class Product : IProduct
    {
        [TrackedProperty] public partial int Quantity { get; set; }

        [field: ProtoIgnore]
        [IgnoreMember, System.Text.Json.Serialization.JsonIgnore]
        public IObjectEnvelope<IProduct>? Envelope { get; private set; }
    }

    [TestMethod]
    public async Task AttachedStateChangesNeitherStoredFieldsNorRoundTripOwnership()
    {
        var services = new ServiceCollection();
        services.AddMemoryRepository<IProduct>("products");
        await using var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredKeyedService<IRepository<IProduct>>("products");
        var saved = (Product)await db.SaveAsync(new Product { Quantity = 3 });
        Assert.IsInstanceOfType<IGeneratedChangeTracking>(saved);
        Assert.IsFalse(saved.IsChanged);
        saved.Quantity = 7;
        Assert.IsTrue(saved.IsChanged);

        var fresh = new Product { Quantity = 7 };
        var packed = MessagePackSerializer.Serialize(saved);
        var protobuf = Encode(saved);
        var json = System.Text.Json.JsonSerializer.Serialize(saved);
        CollectionAssert.AreEqual(MessagePackSerializer.Serialize(fresh), packed);
        CollectionAssert.AreEqual(Encode(fresh), protobuf);
        Assert.AreEqual(System.Text.Json.JsonSerializer.Serialize(fresh), json);
        foreach (var copy in new[] { MessagePackSerializer.Deserialize<Product>(packed),
            Serializer.Deserialize<Product>(new MemoryStream(protobuf)), System.Text.Json.JsonSerializer.Deserialize<Product>(json)! })
        {
            Assert.AreEqual(7, copy.Quantity);
            Assert.IsTrue((await copy.PersistChangesAsync()).HasException);
        }
        Assert.IsTrue((await saved.PersistChangesAsync()).WasStored);

        static byte[] Encode(Product product)
        {
            using var stream = new MemoryStream();
            Serializer.Serialize(stream, product);
            return stream.ToArray();
        }
    }
}
