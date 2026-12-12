using System.Runtime.CompilerServices;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;

namespace Idb.Libraries.Implementation.Serialization;

internal static class EnvelopeBatchEnumeration
{
    internal static async IAsyncEnumerable<IObjectEnvelope<TContract>> ReadAsync<TContract>(
        IEnvelopeRepository<TContract> repository,
        IEnumerable<string> keys,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TContract : class, IStoredContract<TContract>
    {
        await foreach (var batch in ReadWindowsAsync(repository, keys, cancellationToken).ConfigureAwait(false))
        {
            foreach (var envelope in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return envelope;
            }
        }
    }

    internal static async IAsyncEnumerable<IReadOnlyList<IObjectEnvelope<TContract>>> ReadWindowsAsync<TContract>(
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
        if (first is not null)
        {
            yield return new[] { first };
        }

        if (repository is not IBatchedEnvelopeRepository<TContract> batchReader)
        {
            while (iterator.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var envelope = await repository.GetPhysicalAsync(iterator.Current, cancellationToken).ConfigureAwait(false);
                if (envelope is not null)
                {
                    yield return new[] { envelope };
                }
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
            yield return await batchReader.GetPhysicalManyAsync(window, cancellationToken).ConfigureAwait(false);
        }
    }
}
