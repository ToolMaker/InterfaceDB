// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net.Sockets;

namespace InterfaceDB.Networking.DynamicServers;

internal interface IShellOperations
{
    ValueTask<T?> AttemptAsync<T>(Func<CancellationToken, ValueTask<T?>> operation,
        CancellationToken cancellationToken) where T : class;
}

internal sealed class ShellOperations(DynamicServerOptions options, TimeProvider clock) : IShellOperations
{
    // The manager must move on when a remote site fails to respond. A server operation
    // must honour cancellation and a remote shell must fence a late activation by lease.
    public async ValueTask<T?> AttemptAsync<T>(Func<CancellationToken, ValueTask<T?>> operation,
        CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(options.OperationTimeout, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var result = await operation(stop.Token).AsTask().WaitAsync(stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is IOException or TimeoutException or SocketException or HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }
}
