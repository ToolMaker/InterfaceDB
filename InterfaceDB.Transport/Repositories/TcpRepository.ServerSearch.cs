// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

public sealed partial class TcpRepository<TContract>
{
    private ReadPlan? PrepareSearch<T>(Expression<Func<T, bool>> predicate, bool first = false,
        bool authorized = false, bool stream = false)
        where T : class, TContract
    {
        if (!authorized)
        {
            SearchIndexMetadata.ValidateFilter<TContract, T>(predicate);
            ValidatePredicate(predicate, stream);
            if (!stream) RequireRead(typeof(T));
        }
        if (predicate.Body is ConstantExpression || predicate is not Expression<Func<TContract, bool>> contract) return null;
        TcpSearchPlan? Translate() => _translator.Plan(contract, first,
            new(_options.MaximumSnapshotRecords, _options.MaximumSnapshotBytes, _options.StoragePolicy.MaximumStoredObjectBytes),
            _options.RecordProjection as ITcpSearchFields);

        // The repository gate serializes Attach and Prepare for each execution.
        // Reuse the exact attached request, including the flag for a partial First.
        bool attachedFirst = false;
        return new(async (session, token) =>
        {
            if (session.SupportsServerSearch && CanSendSearch())
            {
                var plan = session.AttachedRead?.Payload is { } payload
                    ? new TcpSearchPlan(payload, attachedFirst) : Translate();
                if (plan is { } query && query.Payload.Length <= session.Limits.MaximumPayloadBytes)
                {
                    var matches = await SearchServerAsync(session, query.Payload, query.First, token).ConfigureAwait(false);
                    if (matches is not null) return new PreparedSource(session, Matches: matches);
                }
            }
            return new PreparedSource(session, Search: _options.UseChangeTrackingForSearches ? contract : null);
        }, (limits, allowed) =>
        {
            if ((allowed & RepositoryFeatures.Search) == 0 || !CanSendSearch()
                || Translate() is not { } query || query.Payload.Length > limits.MaximumPayloadBytes) return null;
            attachedFirst = query.First;
            return FirstSearchPage(query.Payload, query.First, limits);
        });
    }

    private static EncodedStoreRequest FirstSearchPage(byte[] query, bool first, TransportLimits limits)
        => new() { Command = EncodedStoreCommand.Search, Payload = query, PageSize = first ? 1 : limits.MaximumPageItems };

    private bool CanSendSearch() => _options.UseServerSearch && ContractHasIndexes && _options.RecordSync is null
        && (_options.RecordProjection is ITcpSearchFields
            || _options.RecordProjection is null && _options.ScopedKeys is null && _options.Encryptor is { IsPassthrough: true }
                && !TcpRepositoryOptions<TContract>.RequiresEncryptedCache
                && _serializer is IStableIndexValueDecoder { SupportsRetainedIndexValues: true });

    private async ValueTask<RemoteEnvelopeRepository<TContract>.Snapshot?> SearchServerAsync(ITcpRepositoryLease session, byte[] query,
        bool first, CancellationToken token)
    {
        var page = await session.ExecuteAsync(FirstSearchPage(query, first, session.Limits), token).ConfigureAwait(false);
        if (!page.Found) return null; // Validated first-page decline only. Errors propagate.
        if (first && page.NextAfterKey is not null) throw new InvalidDataException("Unexpected continuation for a single result.");
        var results = new RemoteEnvelopeRepository<TContract>.Snapshot(_options, new(StringComparer.Ordinal));
        // The envelope reader owns the decoder and its lifecycle. Hand it the first
        // page while retaining this lease. For a single large page the same path
        // can decode the owned records directly, without staging the bytes twice.
        if (page.Payload is not null && _options.UseSnapshotReadAhead && _options.RecordProjection is null
            && (page.NextAfterKey is not null || _options.UseParallelSnapshotDecoding
                && RemoteEnvelopeRepository<TContract>.FitsDecodeWindow(page.Records!.Length)))
            results.PendingSearchPage = page;
        else
            await results.ReadSearchAsync(session, page, session.Limits, token).ConfigureAwait(false);
        // Replay only the matched envelopes through the normal revision, version,
        // identity and materialization checks. The caller's predicate is rechecked.
        return results;
    }
}
