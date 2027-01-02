// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Envelopes
{
    using InterfaceDB.Contracts;

    /// <summary>
    /// Resolves the storage identity and physical location for an envelope.
    /// </summary>
    /// <typeparam name="TContract">Contract type associated with the value.</typeparam>
    public interface IEnvelopeStorageIdentityFactory<TContract>
        where TContract : class, IStoredContract<TContract>
    {
        /// <summary>
        /// Gets the object cardinality used when resolving new storage identities.
        /// </summary>
        StorageObjectCardinality ObjectCardinality { get; }

        /// <summary>
        /// Use <c>envelope.InitializeStorageKey(key)</c> for an unassigned key and set the location as needed.
        /// Preserve the physical key on existing records, including any collision suffix.
        /// </summary>
        /// <param name="envelope">Contract instance being persisted.</param>
        void InitEnvelope(IObjectEnvelope<TContract> envelope);
    }
}
