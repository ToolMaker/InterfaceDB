// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Networking.DynamicServers;

/// <summary>Run this agent on each approved host. The lightweight telemetry source
/// stays available while the forwarding process or in-memory session is stopped.</summary>
public sealed class ServerShell : IServerShell, IAsyncDisposable
{
    private readonly IServerTelemetry _telemetry;
    private readonly IServerInstanceFactory _factory;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private Guid _lease;
    private IServerInstance? _instance;
    private bool _disposed;

    public ServerShell(ServerSite site, IServerTelemetry telemetry, IServerInstanceFactory factory)
    {
        Site = site ?? throw new ArgumentNullException(nameof(site));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public ServerSite Site { get; }

    public ValueTask<ServerSample?> ObserveAsync(ImmutableArray<string> players, CancellationToken cancellationToken) =>
        _telemetry.ObserveAsync(players, cancellationToken);

    public async ValueTask<ServerActivation?> ActivateAsync(Guid leaseId, CancellationToken cancellationToken)
    {
        if (leaseId == Guid.Empty) throw new ArgumentException("Supply a unique server lease.", nameof(leaseId));
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_instance is not null)
                return _lease == leaseId ? new(_lease, _instance) : null;

            _instance = await _factory.CreateAsync(Site, leaseId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("A server factory must supply a live instance.");
            _lease = leaseId;
            // A factory can finish just as its caller times out. Keep the lease visible to
            // ReleaseAsync even if cleanup needs to be retried.
            if (cancellationToken.IsCancellationRequested)
            {
                await RetireAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return new(leaseId, _instance);
        }
        finally { _serial.Release(); }
    }

    public async ValueTask ReleaseAsync(Guid leaseId, CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (leaseId == _lease) await RetireAsync().ConfigureAwait(false);
        }
        finally { _serial.Release(); }
    }

    private async ValueTask RetireAsync()
    {
        if (_instance is null) return;
        await _instance.DisposeAsync().ConfigureAwait(false);
        _instance = null;
        _lease = Guid.Empty;
    }

    public async ValueTask DisposeAsync()
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await RetireAsync().ConfigureAwait(false);
        }
        finally { _serial.Release(); }
    }
}

/// <summary>In-process forwarding instances. Keep one factory per shell. A remote deployment
/// can supply a factory that launches its own service behind the same control interface.</summary>
public sealed class LocalServerFactory : IServerInstanceFactory
{
    private readonly TimeProvider _clock;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private Instance? _active;

    public LocalServerFactory(TimeProvider? clock = null, int capacity = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _clock = clock ?? TimeProvider.System;
        _capacity = capacity;
    }

    public ValueTask<IServerInstance> CreateAsync(ServerSite site, Guid leaseId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_active is not null) throw new InvalidOperationException("The local forwarding slot is busy.");
            _active = new(this, leaseId, new ForwardingTable(site.Id, _capacity, _clock));
            return ValueTask.FromResult<IServerInstance>(_active);
        }
    }

    public PublicationPlan? PlanForwarding(Guid leaseId, string previousHop, IReadOnlyList<PublicationTarget> targets)
    {
        lock (_gate)
            return _active?.Lease == leaseId ? _active.Table.PlanForwarding(previousHop, targets) : null;
    }

    private sealed class Instance(LocalServerFactory owner, Guid lease, ForwardingTable table) : IServerInstance
    {
        public Guid Lease { get; } = lease;
        public ForwardingTable Table { get; } = table;

        public ValueTask<RouteAcknowledgement> StageAsync(RouteStage stage, CancellationToken cancellationToken)
        {
            lock (owner._gate)
            {
                if (!ReferenceEquals(owner._active, this)) throw new IOException("The server lease has expired.");
                return Table.StageAsync(stage, cancellationToken);
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (owner._gate)
                if (ReferenceEquals(owner._active, this)) owner._active = null;
            return ValueTask.CompletedTask;
        }
    }
}
