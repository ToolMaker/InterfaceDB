// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Immutable;
using InterfaceDB.Networking.Routing;
using InterfaceDB.Networking.Routing.Bandwidth;

namespace InterfaceDB.Networking.DynamicServers;

/// <summary>The host supplies approved, measured client-to-site links. A missing link
/// is an unknown path and cannot be inferred from another player's location.</summary>
public interface IServerLinkSource
{
    ValueTask<ImmutableArray<LinkObservation>> ReadAsync(ImmutableArray<string> players, CancellationToken cancellationToken);
}

/// <summary>Run on the installed agent independently of the lifetime of a game session.
/// The host feeds its shared sampler unique received and acknowledged payload bytes.
/// The latest rates and the worst queue and loss since the last poll are retained.</summary>
public sealed class SampledServerTelemetry(RelayTrafficSampler sampler, IServerLinkSource links) : IServerTelemetry
{
    private readonly Lock _gate = new();
    private RelayTrafficWindow? _last;
    private RelayTrafficWindow? _pending;

    public Task RunAsync(TimeSpan interval, CancellationToken cancellationToken,
        Func<(RelayLoad Upload, RelayLoad Download)>? readLoad = null) =>
        sampler.CollectAsync(interval, Publish, cancellationToken, readLoad);

    private bool Publish(RelayTrafficWindow sample)
    {
        lock (_gate)
        {
            _pending = _pending is null ? sample : sample with
            {
                Upload = WithPressure(sample.Upload, _pending.Upload.Load),
                Download = WithPressure(sample.Download, _pending.Download.Load)
            };
        }
        return true;
    }

    private static RelayDelivery WithPressure(RelayDelivery fresh, RelayLoad prior) => fresh with
    {
        Load = fresh.Load with
        {
            QueueDelay = fresh.Load.QueueDelay > prior.QueueDelay ? fresh.Load.QueueDelay : prior.QueueDelay,
            LossFraction = Math.Max(fresh.Load.LossFraction, prior.LossFraction)
        }
    };

    public async ValueTask<ServerSample?> ObserveAsync(ImmutableArray<string> players, CancellationToken cancellationToken)
    {
        var readings = await links.ReadAsync(players, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _last = _pending ?? _last;
            _pending = null;
            return _last is null ? null : new(_last, readings);
        }
    }
}
