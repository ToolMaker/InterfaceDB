// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;

namespace InterfaceDB.Networking.DynamicServers;

internal interface IServerFleet
{
    IReadOnlySet<string> SiteIds { get; }
    Task<Dictionary<string, MeasuredSite>> ObserveAsync(MatchSnapshot frame, CancellationToken cancellationToken);
    ValueTask<ServerActivation?> EnsureAsync(string siteId, CancellationToken cancellationToken);
    Task FinishAsync(Allocation allocation);
    ImmutableArray<ServerStatus> Inspect();
    Task CloseAsync();
}

/// <summary>One slot per configured site. Only the manager mutates a slot. Observations
/// for different sites can proceed in parallel. Reads use immutable status snapshots.</summary>
internal sealed class ServerFleet : IServerFleet
{
    private sealed class Slot(IServerShell shell, ServerSite site)
    {
        public readonly IServerShell Shell = shell;
        public readonly string Id = site.Id;
        // Installed agents can have a fresh window ready when the manager starts.
        public readonly RelayMeter Meter = new(site.Id, site.UploadCeilingKbps, site.DownloadCeilingKbps,
            site.Bandwidth, DateTimeOffset.MinValue);
        public Guid? Lease;
        public ServerActivation? Active;
        public DateTimeOffset? RetireAt;
        public bool Committed;
        public bool Releasing;
        public MeasuredSite? Latest;
        public RelayTrafficWindow? LastWindow;
    }

    private readonly FrozenDictionary<string, Slot> _slots;
    private readonly IServerDirectory _directory;
    private readonly IShellOperations _operations;
    private readonly DynamicServerOptions _options;
    private readonly TimeProvider _clock;
    private ServerStatus[] _status = [];

    public ServerFleet(IEnumerable<IServerShell> shells, IServerDirectory directory, IShellOperations operations,
        DynamicServerOptions options, TimeProvider clock)
    {
        _directory = directory;
        _operations = operations;
        _options = options;
        _clock = clock;
        var sites = new Dictionary<string, Slot>(StringComparer.Ordinal);
        foreach (var shell in shells)
        {
            var site = shell.Site;
            ArgumentNullException.ThrowIfNull(site);
            ArgumentNullException.ThrowIfNull(site.Bandwidth);
            if (options.PollInterval < site.Bandwidth.MinimumWindow || options.PollInterval >= site.Bandwidth.MaximumAge)
                throw new ArgumentException("The monitoring interval must fit every site's measurement window.");
            if (!sites.TryAdd(site.Id, new(shell, site)))
                throw new ArgumentException("Each shell must have a unique site ID.", nameof(shells));
        }
        if (sites.Count == 0) throw new InvalidOperationException("Register at least one approved IServerShell.");
        _slots = sites.ToFrozenDictionary(StringComparer.Ordinal);
        SiteIds = sites.Keys.ToFrozenSet(StringComparer.Ordinal);
        Snapshot(PublishedNetwork.Empty.Allocation);
    }

    public IReadOnlySet<string> SiteIds { get; }

    public async Task<Dictionary<string, MeasuredSite>> ObserveAsync(MatchSnapshot frame, CancellationToken cancellationToken)
    {
        var observed = new ConcurrentDictionary<string, MeasuredSite>(StringComparer.Ordinal);
        var previous = _directory.Current.Allocation;
        await Parallel.ForEachAsync(_slots.Values, new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.MaximumParallelProbes,
            CancellationToken = cancellationToken
        }, async (slot, ct) =>
        {
            if (slot.Releasing || slot.RetireAt <= _clock.GetUtcNow())
                await RetireAsync(slot).ConfigureAwait(false);
            if (slot.Releasing || frame.Players.Count == 0) return;

            var reserved = previous.Usage.GetValueOrDefault(slot.Id);
            var sample = await _operations.AttemptAsync(token => slot.Shell.ObserveAsync(frame.PlayerIds, token), ct)
                .ConfigureAwait(false);
            if (sample?.LostLeaseId is { } lost && slot.Lease == lost)
            {
                _directory.Withdraw(route => route.Lease == lost);
                await RetireAsync(slot).ConfigureAwait(false);
                if (slot.Releasing) return;
            }
            var measured = Read(slot, sample, reserved);
            slot.Latest = measured;
            if (measured is not null) observed.TryAdd(slot.Id, measured);
            if (reserved == default) return;

            // Stop sending through a failed or overloaded site while a new host is being tested.
            if (measured is null || !reserved.Fits(measured.Available))
                _directory.Withdraw(route => route.Route.NextHop == slot.Id);
            else
            {
                // A client may be sending several independent streams over one link.
                var now = _clock.GetUtcNow();
                bool Fits(string player) => measured.Supports(player, previous.LinkDemand[player], now);
                _directory.Withdraw(route => route.Route.NextHop == slot.Id &&
                    (!Fits(route.Route.Flow.Source) || !Fits(route.Route.Flow.Destination)));
            }
        }).ConfigureAwait(false);
        return new(observed, StringComparer.Ordinal);
    }

    private MeasuredSite? Read(Slot slot, ServerSample? sample, Rates reserved)
    {
        if (sample is null || sample.Traffic is null || sample.Links.IsDefault) return null;
        var now = _clock.GetUtcNow();
        RelayBandwidthStatus? status;
        // A game tick can advance faster than the telemetry source. Reusing a still-fresh
        // window must never count as a second confirmation or extend its lifetime.
        try
        {
            status = sample.Traffic == slot.LastWindow
                ? slot.Meter.Inspect(now, reserved.Upload, reserved.Download)
                : slot.Meter.Apply(sample.Traffic, now, reserved.Upload, reserved.Download);
        }
        catch (ArgumentOutOfRangeException) { return null; }
        if (status is null || !slot.Meter.Fresh(now)) return null;
        slot.LastWindow = sample.Traffic;
        var links = new Dictionary<string, LinkObservation>(StringComparer.Ordinal);
        foreach (var link in sample.Links)
        {
            if (link is null || link.Path is null || string.IsNullOrWhiteSpace(link.Source) ||
                link.Destination != slot.Id || link.ValidUntil <= now) continue;
            if (!links.TryAdd(link.Source, link)) return null;
        }
        var expiry = status.Upload.ValidUntil < status.Download.ValidUntil
            ? status.Upload.ValidUntil : status.Download.ValidUntil;
        return new(slot.Id, new(status.Upload.ForwardingKbps, status.Download.ForwardingKbps), expiry!.Value, links);
    }

    public async ValueTask<ServerActivation?> EnsureAsync(string siteId, CancellationToken cancellationToken)
    {
        var slot = _slots[siteId];
        if (slot.Releasing) return null;
        if (slot.Active is not null) return slot.Active;
        var lease = Guid.NewGuid();
        slot.Lease = lease;
        var active = await _operations.AttemptAsync(ct => slot.Shell.ActivateAsync(lease, ct), cancellationToken)
            .ConfigureAwait(false);
        if (active?.LeaseId != lease || active.Participant is null) return null;
        slot.Active = active;
        return active;
    }

    public async Task FinishAsync(Allocation allocation)
    {
        var now = _clock.GetUtcNow();
        var committed = allocation.Groups.Sessions.Select(g => g.ServerLeaseId).ToHashSet();
        foreach (var slot in _slots.Values)
        {
            if (slot.Lease is null) continue;
            if (committed.Contains(slot.Lease))
            {
                slot.Committed = true;
                slot.RetireAt = null;
                continue;
            }
            // An uncommitted replacement has no in-flight work. Retire it immediately.
            slot.RetireAt ??= slot.Committed ? now + _options.DrainTime : now;
            if (slot.RetireAt <= now && !slot.Releasing) await RetireAsync(slot).ConfigureAwait(false);
        }
        Snapshot(allocation);
    }

    private async Task RetireAsync(Slot slot)
    {
        if (slot.Lease is not { } lease) return;
        slot.Releasing = true;
        var completed = await _operations.AttemptAsync<object>(async ct =>
        {
            await slot.Shell.ReleaseAsync(lease, ct).ConfigureAwait(false);
            return slot;
        }, CancellationToken.None).ConfigureAwait(false);
        if (completed is null) return;
        slot.Lease = null;
        slot.Active = null;
        slot.RetireAt = null;
        slot.Committed = slot.Releasing = false;
    }

    public async Task CloseAsync()
    {
        foreach (var slot in _slots.Values) await RetireAsync(slot).ConfigureAwait(false);
        Snapshot(PublishedNetwork.Empty.Allocation);
        if (_slots.Values.Any(slot => slot.Lease is not null))
            throw new IOException("One or more server leases could not be released.");
    }

    private void Snapshot(Allocation current)
    {
        var now = _clock.GetUtcNow();
        var count = current.Membership.Values.CountBy(s => s.HostId, StringComparer.Ordinal).ToDictionary();
        var usable = current.Groups.Sessions.Where(s => s.ValidUntil > now &&
            _slots[s.HostId].Latest is { } site && s.Members.All(m => site.Supports(m, current.LinkDemand[m], now)))
            .Select(s => s.HostId).ToHashSet(StringComparer.Ordinal);
        Volatile.Write(ref _status, _slots.Values.Select(slot =>
        {
            var reserved = current.Usage.GetValueOrDefault(slot.Id);
            var data = slot.Meter.Inspect(now, reserved.Upload, reserved.Download);
            var suspended = reserved != default && (!usable.Contains(slot.Id) || !slot.Committed ||
                !reserved.Fits(new(data.Upload.ForwardingKbps, data.Download.ForwardingKbps)));
            var phase = slot.Releasing ? ServerPhase.ReleasePending :
                slot.RetireAt.HasValue ? ServerPhase.Draining : suspended ? ServerPhase.Suspended :
                slot.Committed ? ServerPhase.Serving : ServerPhase.Dormant;
            return new ServerStatus(slot.Id, phase, slot.Lease, count.GetValueOrDefault(slot.Id), data, slot.RetireAt);
        }).OrderBy(s => s.SiteId, StringComparer.Ordinal).ToArray());
    }

    public ImmutableArray<ServerStatus> Inspect()
    {
        var now = _clock.GetUtcNow();
        DirectionBandwidth Expire(DirectionBandwidth value) =>
            value.ValidUntil > now ? value : value with { ForwardingKbps = 0, RecoveryWindows = 0 };
        return [.. Volatile.Read(ref _status).Select(s =>
        {
            var up = Expire(s.Bandwidth.Upload);
            var down = Expire(s.Bandwidth.Download);
            var phase = s.Phase == ServerPhase.Serving && (up.ForwardingKbps == 0 || down.ForwardingKbps == 0)
                ? ServerPhase.Suspended : s.Phase;
            var data = s.Bandwidth with { Upload = up, Download = down };
            if (phase != ServerPhase.Serving)
                data = data with { ReservedUploadKbps = 0, ReservedDownloadKbps = 0 };
            return s with { Phase = phase, Bandwidth = data };
        })];
    }
}
