// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed class TcpRecordProjectionBufferTests
{
    public enum Priority : byte { Normal, High }
    public interface ICommonFields
    {
        Priority? Level { get; set; }
    }

    public interface IFields : ICommonFields, IStoredContract<IFields>
    {
        byte[] Data { get; set; }
        int ServerValue { get; set; }
    }

    private sealed class Fields : IFields
    {
        public Priority? Level { get; set; }
        public byte[] Data { get; set; } = [];
        public int ServerValue { get; set; }
        public IObjectEnvelope<IFields>? Envelope { get; private set; }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void BufferedView_PreservesFieldAndReceiptBytesAndBounds(bool sync)
    {
        var projection = new TcpRecordFields<IFields>("buffer-v1", () => new Fields())
            .Editable(x => x.Level).Editable(x => x.Data).ReadOnly(x => x.ServerValue);
        IFields source = new Fields { Level = sync ? Priority.High : null, Data = [1, 2, 3], ServerValue = 42 };
        var reference = new TcpRecordReference("id-0", 123);
        RecordReceipt? receipt = sync ? new RecordReceipt(Guid.NewGuid(), false) : null;
        var original = projection.EncodeView(source);
        var proofs = new TcpRecordProofs(new byte[32], "people", TcpRepositoryTests.Manifest(),
            DataAccessScope.Unrestricted, new("issuer", "test"));
        var expected = TcpRecordProtocol.View(reference, proofs, original, 1024, receipt);
        var actual = TcpRecordProtocol.BufferedView(reference, proofs, projection, source, expected.Payload.Length, receipt);
        Assert.AreEqual(expected.Key, actual.Key);
        CollectionAssert.AreEqual(expected.Payload, actual.Payload);
        var failure = Assert.ThrowsExactly<RemoteStoreException>(() =>
            TcpRecordProtocol.BufferedView(reference, proofs, projection, source, expected.Payload.Length - 1, receipt));
        Assert.AreEqual(RemoteErrorCode.LimitExceeded, failure.Code);
        var decoded = projection.DecodeView(original);
        Assert.AreEqual(source.Level, decoded.Level);
        Assert.AreEqual(source.ServerValue, decoded.ServerValue);
        CollectionAssert.AreEqual(source.Data, decoded.Data);
        source.Data[0] = 7;
        Assert.AreEqual((byte)1, decoded.Data[0]);
        var edited = projection.ApplyEdit(new Fields { ServerValue = 5 }, projection.EncodeEdit(source));
        Assert.AreEqual(5, edited.ServerValue);
        Assert.AreEqual(source.Level, edited.Level);
        CollectionAssert.AreEqual(source.Data, edited.Data);
    }
}
