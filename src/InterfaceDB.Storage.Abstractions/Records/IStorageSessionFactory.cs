// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>
/// Open one store with its own lifetime, validated provider options and exclusive writer lease.
/// The factory owns cleanup on a failed open. The caller disposes a successfully returned session.
/// </summary>
public interface IStorageSessionFactory<in TOptions, TSession> where TSession : class, IAsyncDisposable
{
    ValueTask<TSession> OpenAsync(string directory, TOptions options, CancellationToken cancellationToken = default);
}
