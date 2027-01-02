// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Engine.Storage.Memory;

public sealed class InMemorySequentialLongEnvelopeKeyFactory<TContract> : IEnvelopeKeyFactory<TContract, long>
    where TContract : class, IStoredContract<TContract>
{
    private long _current;

    public long CreateKey(TContract instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Interlocked.Increment(ref _current);
    }
}
