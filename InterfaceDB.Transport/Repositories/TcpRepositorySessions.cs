// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>One owner per repository. The repository gate serializes acquisition, return and disposal.</summary>
internal interface ITcpRepositorySessions : IDisposable
{
    ValueTask<ITcpRepositoryLease> OpenDiscoveryAsync(TcpStoreClientOptions options, CancellationToken token);
    ValueTask<ITcpRepositoryLease> OpenAsync(TcpStoreClientOptions options, CancellationToken token);
}

internal interface ITcpRepositoryLease : IEncodedEnvelopeStore, IEncodedStoreLimits
{
    string ScopeIdentity { get; }
    AccountIdentity? AccountIdentity { get; }
    bool SupportsServerSearch { get; }
    bool SupportsKeyedReads { get; }
    EncodedStoreRequest? AttachedRead { get; }

    // Only a successful logical operation may return an idle transport. Dispose alone
    // always discards the connection, even after a local (non-transport) error.
    ValueTask CompleteAsync(CancellationToken token);
}

// Immutable, non-secret identifiers only. These constrain where an ID or search
// term may be sent before a new handshake response. They grant no access.
internal sealed record InlineReadBinding(string Alias, CompatibilityManifest Manifest, string? StorageAccess,
    string? RequestedScope, string ScopeIdentity, AccountIdentity Account, EncodedStoreCapabilities Capabilities,
    TransportLimits RequestedLimits, TransportLimits Limits)
{
    internal bool Matches(TcpStoreClientOptions options)
        => options.StoreAlias == Alias && options.Manifest == Manifest && options.RequiredStorageAccess == StorageAccess
            && options.RequestedScope == RequestedScope && options.ExpectedScopeIdentity == ScopeIdentity
            && options.ExpectedAccountIdentity == Account && options.RequiredCapabilities == Capabilities
            && options.Limits == RequestedLimits;
}

/// <summary>One private socket. No credential, principal, store, authorization or revision state.</summary>
internal sealed class RepositoryTransport(TcpClient client, SslStream stream, (string Host, int Port) endpoint,
    bool reusable) : IDisposable
{
    private int _disposed;
    private readonly X509Certificate? _peer = reusable ? stream.RemoteCertificate : null;
    internal bool LeasesNegotiated { get; } = reusable;
    internal bool CanReuse => _peer is X509Certificate2 certificate && DateTime.UtcNow < certificate.NotAfter.ToUniversalTime();
    internal SslStream Stream => stream;
    internal bool ConnectionLoginAccepted => (Features & RepositoryFeatures.ConnectionLogin) != 0;
    internal RepositoryFeatures Features { get; set; }
    internal InlineReadBinding? ReadBinding { get; set; }
    internal (string Host, int Port) Endpoint => endpoint;
    internal void Abort() => client.Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        client.Dispose();
        stream.Dispose();
        _peer?.Dispose();
    }
}

internal sealed class TcpRepositorySessions : ITcpRepositorySessions
{
    private readonly Lock _sync = new();
    private RepositoryTransport? _idle;
    private Timer? _expiry;
    private long _expiresAt;

    public async ValueTask<ITcpRepositoryLease> OpenDiscoveryAsync(TcpStoreClientOptions options, CancellationToken token)
        => await TcpEncodedEnvelopeStore.OpenDiscoveryLeaseAsync(options, Park, token).ConfigureAwait(false);

    public async ValueTask<ITcpRepositoryLease> OpenAsync(TcpStoreClientOptions options, CancellationToken token)
    {
        if (!options.ReuseRepositoryConnections && !options.NegotiateServerSearch && !options.NegotiateKeyedReads
            && !options.NegotiateCommittedRead)
            return await TcpEncodedEnvelopeStore.ConnectAsync(options, token).ConfigureAwait(false);

        RepositoryTransport? previous;
        lock (_sync)
        {
            previous = _idle;
            _idle = null;
            _expiry?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (previous is not null && Environment.TickCount64 >= _expiresAt)
        {
            previous.Dispose();
            previous = null;
        }
        try
        {
            return await TcpEncodedEnvelopeStore.OpenRepositoryLeaseAsync(options, previous, Park, token).ConfigureAwait(false);
        }
        catch
        {
            // Includes token acquisition, route resolution and options validation failures.
            previous?.Dispose();
            throw;
        }
    }

    private void Park(RepositoryTransport transport, TimeSpan idle)
    {
        lock (_sync)
        {
            if (_expiry is null)
            {
                // An idle socket must not retain the caller's AsyncLocals.
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                _expiry = new Timer(static owner => ((TcpRepositorySessions)owner!).Expire(), this,
                    Timeout.Infinite, Timeout.Infinite);
            }
            _expiresAt = Environment.TickCount64 + (long)idle.TotalMilliseconds;
            _idle = transport;
            _expiry.Change(idle, Timeout.InfiniteTimeSpan);
        }
    }

    private void Expire()
    {
        RepositoryTransport? expired;
        lock (_sync)
        {
            if (_idle is null) return;
            // A callback queued for the preceding lease must not close the new one.
            var remaining = _expiresAt - Environment.TickCount64;
            if (remaining > 0)
            {
                _expiry!.Change(remaining, Timeout.Infinite);
                return;
            }
            expired = _idle;
            _idle = null;
        }
        expired.Dispose();
    }

    public void Dispose()
    {
        RepositoryTransport? idle;
        lock (_sync)
        {
            _expiry?.Dispose();
            _expiry = null;
            idle = _idle;
            _idle = null;
        }
        idle?.Dispose();
    }
}
