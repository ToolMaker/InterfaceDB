// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes
{
    public interface IReaderAndWriter<TContract>  
        where TContract : class, IStoredContract<TContract>
    {
        IObjectReader<TContract> Reader { get; }
        IObjectWriter<TContract> Writer { get; }
    }
}
