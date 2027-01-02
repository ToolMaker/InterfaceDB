// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>
/// Provider-neutral lease abstraction for protecting storage writes.
/// </summary>
public interface IStorageWriteLock
{
    /// <summary>
    /// Acquires an exclusive write lock for the supplied provider locator.
    /// </summary>
    ValueTask<IAsyncDisposable> AcquireAsync(
        string providerLocator,
        CancellationToken cancellationToken = default);
}
