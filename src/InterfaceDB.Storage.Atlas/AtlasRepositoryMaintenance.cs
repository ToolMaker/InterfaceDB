// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Maintenance;
using InterfaceDB.Engine.Storage.Atlas;

namespace InterfaceDB.Repositories.Adapters.Embedded;

public interface IAtlasConcurrentRepositoryMaintenance<TContract> : ICompactionMaintenance<TContract>
    where TContract : class, IStoredContract<TContract>
{
    ValueTask<AtlasConcurrentCompactionResult> CompactConcurrentAsync(CancellationToken cancellationToken = default);
}

public sealed partial class AtlasCoreEnvelopeRepository<TContract> : IAtlasConcurrentRepositoryMaintenance<TContract>
    where TContract : class, IStoredContract<TContract>
{
    public IMaintenanceSubscription SubscribeMaintenance(
        Func<MaintenanceNotification, CancellationToken, ValueTask> handler, CancellationToken lifetime = default) =>
        GetCompactionScheduler().SubscribeMaintenance(handler, lifetime);

    public async ValueTask<CompactionEstimate> EstimateCompactionAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(false, cancellationToken).ConfigureAwait(false);
        return await Store.EstimateConcurrentCompactionAsync(_options.ConcurrentCompaction, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CompactionRunResult> RunCompactionAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(false, cancellationToken).ConfigureAwait(false);
        return await GetCompactionScheduler().RunAsync(manual, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AtlasConcurrentCompactionResult> CompactConcurrentAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(false, cancellationToken).ConfigureAwait(false);
        return await GetCompactionScheduler().ObserveAsync(CompactConcurrentCoreAsync, static r => r.Work, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AtlasConcurrentCompactionResult> CompactConcurrentCoreAsync(CancellationToken token)
    {
        var watermark = _embedded.TotalMutations;
        var result = await Store.CompactConcurrentAsync(_options.ConcurrentCompaction, token).ConfigureAwait(false);
        _maintenance.Compacted(watermark, result.Published);
        return result;
    }

    private CompactionWorkResult SummarizeLegacy(AtlasCoreCompactionResult result) =>
        new(result.FramesCopied, result.BytesCopied, result.BytesReclaimed, RetentionStatistics.RetainedBytes);

    private CompactionScheduler GetCompactionScheduler() => _lifetime.GetScheduler();

    private CompactionScheduler CreateScheduler()
        => new(
        token => Store.EstimateConcurrentCompactionAsync(_options.ConcurrentCompaction, token),
        async token => _options.ConcurrentCompaction is not null
            ? (await CompactConcurrentCoreAsync(token).ConfigureAwait(false)).Work
            : SummarizeLegacy(await CompactLegacyCoreAsync(token).ConfigureAwait(false)),
        _options.CompactionSchedule);
}
