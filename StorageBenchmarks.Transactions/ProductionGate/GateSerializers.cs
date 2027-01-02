// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Serialization;
using InterfaceDB.Serialization.MessagePack;
using InterfaceDB.Serialization.Protobuf;

namespace InterfaceDB.Development.Benchmarks.Transactions.ProductionGate;

internal static class GateSerializers
{
    public static IRevisionObjectSerializer<IProductionGateRecord> CreateProtobuf()
        => CreateProtobuf(stableIndexes: false);

    public static IRevisionObjectSerializer<IProductionGateRecord> CreateProtobuf(bool stableIndexes)
    {
        return new ProtobufSchema<IProductionGateRecord>()
            .Map<ProductionGateRecord>("production-gate-record-v1",
                (1, nameof(ProductionGateRecord.Id)),
                (2, nameof(ProductionGateRecord.Name)),
                (3, nameof(ProductionGateRecord.Age)),
                (4, nameof(ProductionGateRecord.Role)),
                (5, nameof(ProductionGateRecord.Content)),
                (6, nameof(ProductionGateRecord.Revision)))
            .Build(supportsRetainedIndexValues: stableIndexes);
    }

    public static IRevisionObjectSerializer<IProductionGateRecord> CreateMessagePack() =>
        new BinaryObjectSerializer<IProductionGateRecord>(
            runtimeTypeAllowlist: new(typeof(ProductionGateRecord))) { SupportsRetainedIndexValues = false };

    // Include the actual vendor DLLs in run provenance without compiling against their APIs.
    internal static IEnumerable<Assembly> RuntimeDependencies()
    {
        Assembly[] providers = [typeof(BinaryObjectSerializer<>).Assembly, typeof(ProtobufObjectSerializer<>).Assembly];
        return providers.Concat(providers.SelectMany(provider => provider.GetReferencedAssemblies())
            .Where(name => name.Name is "MessagePack" or "SerializerFoundation" or "protobuf-net" or "protobuf-net.Core")
            .Select(Assembly.Load));
    }
}
