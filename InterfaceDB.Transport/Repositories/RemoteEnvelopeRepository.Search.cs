using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;
using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp.Repositories;

internal sealed partial class RemoteEnvelopeRepository<TContract>
{
    private HashSet<string>? _candidates;

    // Called once under the stable operation lease, before exposing any envelopes to a
    // predicate. The normal passthrough manager evaluates the entire expression
    // against freshly materialized objects, including any residual conditions.
    internal async ValueTask<bool> PrepareSearchAsync(RepositorySearchIndex<TContract> index,
        Expression<Func<TContract, bool>>? predicate, CancellationToken token)
    {
        try
        {
            var changes = await LoadAsync(token, batchChanges: true).ConfigureAwait(false);
            var ready = _directory is not null && index.Refresh(changes, _envelopes, _options.StoragePolicy, token);
            if (!ready) index.Clear();
            if (ready && predicate is not null) _candidates = index.Select(predicate);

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
                throw new InvalidDataException("An index candidate has no verified revision.");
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
                throw new InvalidDataException("An indexed record is missing from the remote store.");
            foreach (var record in page.Records)
            {
                token.ThrowIfCancellationRequested();
                if (!_directory!.TryGet(record.Key, out var prior) || record.Payload.Length != prior.Bytes)
                    throw new InvalidDataException("The stored record does not match the change history.");
                _payloads.Add(record.Key, record.Payload);
                if (Validate(record.Key).RevisionTimestampUtcMicroseconds != prior.Revision)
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
