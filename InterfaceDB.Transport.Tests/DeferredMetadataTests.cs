// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DeferredMetadata_ReceiptAndRevisionMatchNormalEncoding(bool protobuf)
    {
        IRevisionObjectSerializer<IRemotePerson> serializer = protobuf ? CreateProtobufSerializer()
            : new BinaryObjectSerializer<IRemotePerson>(runtimeTypeAllowlist: new(typeof(RemotePerson)));
        var deferred = (IDeferredEnvelopeMetadata)serializer;
        Assert.IsTrue(deferred.CanDeferRevision(typeof(RemotePerson)));
        IObjectEnvelope<IRemotePerson> row = new FileObjectEnvelope<IRemotePerson>
        {
            EnvelopeCacheKey = "one", VersionTag = "1.0.0", CacheObjectInstance = true,
            ObjectInstance = new RemotePerson { Name = "test ☀", Score = -87 }
        };

        foreach (var (oldSize, newSize) in new[] { (-1, 2), (0, 0), (128, 128), (255, 256), (256, 255), (512, 1) })
        {
            row.RevisionTimestampUtcMicroseconds = 127;
            row.ExtensionMetadata = oldSize == -1 ? null : new byte[oldSize];
            var data = serializer.Serialize(row);
            var next = Enumerable.Range(0, newSize).Select(i => (byte)(i + 1)).ToArray();
            Assert.ThrowsExactly<InvalidDataException>(() => deferred.WriteRevisionAndMetadata(data, 126, 128, next));
            var revised = deferred.WriteRevisionAndMetadata(data, 127, 128, next);
            row.ExtensionMetadata = next;
            row.RevisionTimestampUtcMicroseconds = 128;
            CollectionAssert.AreEqual(serializer.Serialize(row), revised);
            var restored = serializer.Deserialize(revised);
            Assert.AreEqual(128L, restored.RevisionTimestampUtcMicroseconds);
            CollectionAssert.AreEqual(next, restored.ExtensionMetadata!);
            Assert.AreEqual(-87, restored.ObjectInstance!.Score);
            Assert.AreEqual("test ☀", restored.ObjectInstance.Name);
        }
    }
}
