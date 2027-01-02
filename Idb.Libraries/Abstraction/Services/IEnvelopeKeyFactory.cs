// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Envelopes
{
    using InterfaceDB.Contracts;

    /// <summary>
    /// Creates a storage key value for a contract instance.
    /// </summary>
    /// <typeparam name="TContract">Contract type associated with the value.</typeparam>
    /// <typeparam name="TKey">Key value type produced by the factory.</typeparam>
    public interface IEnvelopeKeyFactory<TContract, TKey>
        where TContract : class, IStoredContract<TContract>
    {
        /// <summary>
        /// Creates a new key for the supplied contract instance.
        /// </summary>
        TKey CreateKey(TContract instance);
    }
}
