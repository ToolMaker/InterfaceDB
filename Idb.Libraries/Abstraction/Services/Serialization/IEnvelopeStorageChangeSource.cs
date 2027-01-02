// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>
/// Emits committed storage changes for envelope payloads.
/// </summary>
public interface IEnvelopeStorageChangeSource<TContract> : IAsyncDisposable
    where TContract : class, IStoredContract<TContract>
{
    event Func<EnvelopeStorageChange, ValueTask>? Changed;

    ValueTask StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reconciles the watcher snapshot with the backing store.
    /// </summary>
    ValueTask RescanAsync(CancellationToken cancellationToken = default);
}
