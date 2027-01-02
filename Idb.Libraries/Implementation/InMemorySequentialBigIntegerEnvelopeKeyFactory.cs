// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Numerics;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Engine.Storage.Memory;

public sealed class InMemorySequentialBigIntegerEnvelopeKeyFactory<TContract> : IEnvelopeKeyFactory<TContract, BigInteger>
    where TContract : class, IStoredContract<TContract>
{
    private readonly object _gate = new();
    private BigInteger _current;

    public BigInteger CreateKey(TContract instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        lock (_gate)
        {
            _current += BigInteger.One;
            return _current;
        }
    }
}
