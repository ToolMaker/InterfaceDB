// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>Optional hint for bounded index candidate windows. Re-evaluated between batches.</summary>
internal interface IIndexedReadWindow
{
    int MaximumKeys { get; }
}

/// <summary>Rehydration has no field decryption, contextual side effects or write-back.</summary>
internal interface IParallelEnvelopeLifecycle
{
    bool SupportsParallelReads { get; }
}

/// <summary>Optional bounded multi-key materialization capability for envelope providers.</summary>
public interface IBatchedEnvelopeRepository<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Returns materialized envelopes in requested order, omitting missing keys. Callers supply
    /// bounded windows; providers retain their normal caching, cancellation and visibility rules.
    /// </summary>
    ValueTask<IReadOnlyList<IObjectEnvelope<TContract>>> GetPhysicalManyAsync(
        IReadOnlyList<string> physicalStorageKeys,
        CancellationToken cancellationToken = default);
}
