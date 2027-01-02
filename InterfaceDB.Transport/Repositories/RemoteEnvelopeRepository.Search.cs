// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp.Repositories;

// Internal control flow only. A short batch can mean a provider error, and a
// changed payload can be a replay. Require an independent read in the same
// authorized lease, then check that the rebuilt directory agrees with it.
internal sealed class StaleSearchReferenceException : Exception
{
    private readonly HashSet<string>? _missing;
    private readonly EncodedRecord? _newer;
    private readonly long _revision;

    internal StaleSearchReferenceException(IEnumerable<string> keys, EncodedRecord[] records)
        : base("An indexed record is missing from the store.")
    {
        _missing = new(keys, StringComparer.Ordinal);
        foreach (var record in records) _missing.Remove(record.Key);
    }

    internal StaleSearchReferenceException(EncodedRecord newer, long revision)
        : base("An indexed revision is behind the store.")
        => (_newer, _revision) = (newer, revision);

    internal async ValueTask ConfirmAsync(IEncodedEnvelopeStore store, CancellationToken token)
    {
        if (_newer is { } row)
        {
            var current = await store.GetAsync(row.Key, token).ConfigureAwait(false);
            if (current is null || !row.Payload.AsSpan().SequenceEqual(current))
                throw new InvalidDataException("The batch revision disagrees with the current record.");
            return;
        }
        foreach (var key in _missing!)
            if (await store.GetAsync(key, token).ConfigureAwait(false) is not null)
                throw new InvalidDataException("The batch omitted a current record.");
    }

    internal void Verify(RepositoryKeyDirectory directory)
    {
        if (_newer is { } row)
        {
            if (!directory.TryGet(row.Key, out var entry) || entry.Revision != _revision || entry.Bytes != row.Payload.Length)
                throw new InvalidDataException("The snapshot disagrees with the current revision.");
            return;
        }
        foreach (var key in _missing!)
            if (directory.TryGet(key, out _))
                throw new InvalidDataException("The snapshot still contains a missing record.");
    }
}

internal sealed partial class RemoteEnvelopeRepository<TContract>
{
    private HashSet<string>? _candidates;

    // Called once under the stable operation lease, before exposing any envelopes to a
    // predicate. The normal passthrough manager evaluates the entire expression
    // against freshly materialized objects, including any residual conditions.
    public async ValueTask<bool> PrepareSearchAsync(RepositorySearchIndex<TContract> index,
        Expression<Func<TContract, bool>>? predicate, CancellationToken token,
        AuthorizedSearchPage<TContract>? page = null, StaleSearchReferenceException? recovery = null)
    {
        try
        {
            var changes = await LoadAsync(token, batchChanges: true).ConfigureAwait(false);
            if (recovery is not null)
                recovery.Verify(_directory ?? throw new InvalidDataException("Search history became unavailable."));
            var ready = _directory is not null && index.Refresh(changes, _envelopes, _options.StoragePolicy, token);
            if (!ready) index.Clear();
            if (ready && page is not null) _candidates = index.Select(page, token);
            else if (ready && predicate is not null) _candidates = index.Select(predicate);

            // A planner scan needs all records in provider order. A change window
            // contains only changed records, even if no keys were returned.
            if (changes is not null && _candidates is null && (predicate is not null || !ready))
            {
                _directory = null;
                _payloads.Clear();
                _envelopes.Clear();
                await LoadAsync(token).ConfigureAwait(false);
            }
            return ready;
        }
        catch
        {
            index.Clear();
            throw;
        }
    }

    private async IAsyncEnumerable<IObjectEnvelope<TContract>> ReadCandidatesAsync(
        [EnumeratorCancellation] CancellationToken token)
    {
        var limits = _options.Connection.Limits;
        // Include the host's physical partition prefix. The response budget also
        // covers the (smaller) request. Preserve planner order even when a provider
        // returns a batch in another order or some candidates were just refreshed.
        var budget = limits.MaximumFrameBytes - TransportValidation.FrameOverheadReserve
            - limits.MaximumKeyBytes - ScopedEncodedStore.PrefixBytes;
        var window = new List<string>(Math.Min(_candidates!.Count, limits.MaximumBatchItems));
        var remaining = budget;
        foreach (var key in _candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!_directory!.TryGet(key, out var entry))
                throw new StaleSearchReferenceException([key], []);
            var size = _payloads.ContainsKey(key) ? 0 : entry.Bytes + Encoding.UTF8.GetByteCount(key)
                + ScopedEncodedStore.PrefixBytes + TransportValidation.RecordOverheadReserve;
            if (window.Count == limits.MaximumBatchItems || (size > remaining && window.Count > 0))
            {
                await FetchWindowAsync(window, token).ConfigureAwait(false);
                foreach (var candidate in window) yield return _envelopes[candidate];
                window.Clear();
                remaining = budget;
            }
            window.Add(key);
            remaining -= size;
        }
        if (window.Count == 0) yield break;
        await FetchWindowAsync(window, token).ConfigureAwait(false);
        foreach (var candidate in window) yield return _envelopes[candidate];
    }

    private async ValueTask FetchWindowAsync(List<string> window, CancellationToken token)
    {
        var missing = window.Where(key => !_payloads.ContainsKey(key)).ToArray();
        if (missing.Length == 0) return;
        try
        {
            var page = await _store.ExecuteAsync(new() { Command = EncodedStoreCommand.GetMany, Keys = missing },
                token).ConfigureAwait(false);
            // TransportValidation has already checked membership and multiplicity.
            if (page.Records!.Length != missing.Length)
                throw new StaleSearchReferenceException(missing, page.Records);
            foreach (var record in page.Records)
            {
                token.ThrowIfCancellationRequested();
                if (!_directory!.TryGet(record.Key, out var prior))
                    throw new InvalidDataException("The stored record does not match the change history.");
                _payloads.Add(record.Key, record.Payload);
                var revision = Validate(record.Key).RevisionTimestampUtcMicroseconds;
                if (revision > prior.Revision) throw new StaleSearchReferenceException(record, revision);
                if (revision != prior.Revision || record.Payload.Length != prior.Bytes)
                    throw new InvalidDataException("The revision does not match the change history.");
            }
        }
        catch
        {
            _directory!.Clear();
            throw;
        }
    }
}
