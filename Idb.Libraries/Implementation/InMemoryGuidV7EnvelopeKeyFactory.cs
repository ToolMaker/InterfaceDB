// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Envelopes;

namespace InterfaceDB.Engine.Storage.Memory;

public sealed class InMemoryGuidV7EnvelopeKeyFactory<TContract> : IEnvelopeKeyFactory<TContract, Guid>
    where TContract : class, IStoredContract<TContract>
{
    public Guid CreateKey(TContract instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Guid.CreateVersion7();
    }
}
