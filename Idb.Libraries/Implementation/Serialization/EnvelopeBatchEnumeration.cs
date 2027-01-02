// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

internal static class EnvelopeBatchEnumeration
{
    internal static async IAsyncEnumerable<IObjectEnvelope<TContract>> ReadAsync<TContract>(
        IEnvelopeRepository<TContract> repository,
        IEnumerable<string> keys,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TContract : class, IStoredContract<TContract>
    {
        await foreach (var batch in ReadIndexedWindowsAsync(repository, keys, cancellationToken).ConfigureAwait(false))
        {
            foreach (var envelope in batch.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return envelope;
            }
        }
    }

    // Keep the requested IDs only when a provider omits records. The list is borrowed
    // from the current iteration. Only the discrepancy path allocates a repair list.
    internal readonly struct Window<T> where T : class, IStoredContract<T>
    {
        internal IReadOnlyList<IObjectEnvelope<T>> Rows { get; }
        private readonly object? _missing;
        internal bool Incomplete => _missing is not null;

        internal Window(string key, IObjectEnvelope<T>? row)
        {
            Rows = row is null ? Array.Empty<IObjectEnvelope<T>>() : new[] { row };
            _missing = row is null ? key : null;
        }

        internal Window(IReadOnlyList<string> requested, IReadOnlyList<IObjectEnvelope<T>> rows)
        {
            Rows = rows;
            _missing = rows.Count == requested.Count ? null : requested;
        }

        internal IReadOnlyList<string> MissingKeys()
        {
            if (_missing is null) return Array.Empty<string>();
            if (_missing is string key) return [key];
            var requested = (IReadOnlyList<string>)_missing;
            if (Rows.Count > requested.Count) throw InvalidBatch();
            var missing = new List<string>(requested.Count - Rows.Count);
            int next = 0;
            foreach (var id in requested)
            {
                if (next < Rows.Count && Rows[next]?.EnvelopeCacheKey == id) next++;
                else missing.Add(id);
            }
            if (next != Rows.Count) throw InvalidBatch();
            return missing;

            static InvalidDataException InvalidBatch() => new("Unexpected or unordered physical records in an indexed read.");
        }
    }

    internal static async IAsyncEnumerable<Window<TContract>> ReadIndexedWindowsAsync<TContract>(
        IEnvelopeRepository<TContract> repository,
        IEnumerable<string> keys,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TContract : class, IStoredContract<TContract>
    {
        using var iterator = keys.GetEnumerator();
        // Do no speculative I/O before yielding the first candidate. SearchFirst can stop here.
        if (!iterator.MoveNext())
        {
            yield break;
        }

        var first = await repository.GetPhysicalAsync(iterator.Current, cancellationToken).ConfigureAwait(false);
        yield return new(iterator.Current, first);

        if (repository is not IBatchedEnvelopeRepository<TContract> batchReader)
        {
            while (iterator.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var envelope = await repository.GetPhysicalAsync(iterator.Current, cancellationToken).ConfigureAwait(false);
                yield return new(iterator.Current, envelope);
            }

            yield break;
        }

        var hint = batchReader as IIndexedReadWindow;
        var window = new List<string>(keys is ICollection<string> set ? Math.Min(set.Count, hint?.MaximumKeys ?? 64) : 64);
        while (true)
        {
            var windowSize = hint?.MaximumKeys ?? 64;
            window.Clear();
            while (window.Count < windowSize && iterator.MoveNext())
            {
                window.Add(iterator.Current);
            }

            if (window.Count == 0)
            {
                yield break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            yield return new(window, await batchReader.GetPhysicalManyAsync(window, cancellationToken).ConfigureAwait(false));
        }
    }
}
