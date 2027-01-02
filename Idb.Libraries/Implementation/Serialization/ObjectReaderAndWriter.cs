// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes
{
    public class ObjectReaderAndWriter<TContract> : IReaderAndWriter<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        public ObjectReaderAndWriter(
            IObjectReader<TContract> reader,
            IObjectWriter<TContract> writer)
        {
            Reader = reader ?? throw new ArgumentNullException(nameof(reader));
            Writer = writer ?? throw new ArgumentNullException(nameof(writer));
        }

        public IObjectReader<TContract> Reader { get; }

        public IObjectWriter<TContract> Writer { get; }
    }
}
