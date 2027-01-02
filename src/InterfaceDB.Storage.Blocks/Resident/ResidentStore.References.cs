// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Records;

namespace InterfaceDB.Engine.Storage.Resident;

internal sealed partial class ResidentStore<TRecord, TCheckpoint>
{
    private readonly object _publication = new();
    private ReferenceView? _references;

    // A matching physical snapshot is required for verified history reads even
    // when the regular record path serves every value from memory.
    private ReferenceView Capture() => new(_snapshots.OpenReadSnapshot(), _backing.Unpack);

    private void Publish(ResidentRoot? root)
    {
        var references = root is null ? null : Capture();
        ReferenceView? previous;
        lock (_publication)
        {
            previous = _references;
            _references = references;
            Volatile.Write(ref _root, root);
        }
        previous?.Release();
    }

    // Pinned readers use the provider's ordinary verified window, including its
    // concurrency limits and CRCs. The directory validates the returned identity,
    // length and checksum even when the provider delivers rows in physical order.
    private sealed class ReferenceView(IJournalReadSnapshot<TRecord> physical,
        Func<TRecord, (string Key, byte[] Payload)> unpack)
    {
        private int _holders = 1;

        internal void Retain() => Interlocked.Increment(ref _holders);
        internal void Release()
        {
            if (Interlocked.Decrement(ref _holders) == 0) physical.Dispose();
        }

        internal async ValueTask<byte[]?> VerifyAsync(ResidentRoot root, string key, byte[] candidate, CancellationToken token)
        {
            var actual = physical is IVerifiedJournalReader verified
                ? await verified.ReadVerifiedAsync(key, candidate, token).ConfigureAwait(false)
                : await physical.GetAsync(key, token).ConfigureAwait(false);
            if (!root.Records.TryGetValue(key, out var entry))
            {
                if (actual is not null) throw new InvalidDataException("Unexpected durable journal record.");
                return null;
            }
            var bytes = entry.Verify(actual);
            return ReferenceEquals(bytes, candidate) || bytes.AsSpan().SequenceEqual(candidate) ? candidate : bytes;
        }

        internal async ValueTask<byte[]?> GetAsync(ResidentRoot root, string key, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            physical.ThrowIfUnavailable();
            if (!root.Records.TryGetValue(key, out var entry)) return null;
            if (!entry.Referenced) return entry.Copy();
            return entry.Verify(await physical.GetAsync(key, token).ConfigureAwait(false));
        }

        internal async ValueTask<IReadOnlyList<ResidentRecord>> ManyAsync(
            ResidentRoot root, IReadOnlyList<string> keys, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(keys);
            physical.ThrowIfUnavailable();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<ResidentRecord>(Math.Min(keys.Count, root.Records.Count));
            Dictionary<string, int>? positions = null;
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                if (!seen.Add(key) || !root.Records.TryGetValue(key, out var entry)) continue;
                if (!entry.Referenced) result.Add(entry.Read());
                else
                {
                    (positions ??= new(StringComparer.Ordinal)).Add(key, result.Count);
                    result.Add(default);
                }
            }
            if (positions is null) return result;
            var values = await physical.ReadManyAsync(positions.Keys.ToArray(), token).ConfigureAwait(false);
            foreach (var item in values)
            {
                token.ThrowIfCancellationRequested();
                var (key, bytes) = unpack(item);
                if (!positions.Remove(key, out var index))
                    throw new InvalidDataException("Unexpected record in backing read window.");
                result[index] = new(key, root.Records[key].Verify(bytes));
            }
            if (positions.Count != 0) throw new InvalidDataException("Committed record missing from backing window.");
            return result;
        }
    }
}
