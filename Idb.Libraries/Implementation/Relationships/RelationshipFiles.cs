// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Repositories.Relationships;

// File watchers can lag other processes. Capture both inventories while all participating
// File writers are excluded, then release the leases BEFORE materialization or predicates.
internal static class RelationshipFiles
{
    internal static void ValidateRoots(IRelationshipFileLease? first, IRelationshipFileLease? second)
    {
        if (first is null || second is null) return;
        if (Contains(first.Root, second.Root) || Contains(second.Root, first.Root))
            throw new NotSupportedException("Use independent, non-overlapping roots for File relationships.");

        static bool Contains(string parent, string path)
        {
            var comparer = FileSystemPathIdentity.ResolveComparer(parent);
            for (var current = path; current is not null; current = Path.GetDirectoryName(current))
                if (comparer.Equals(parent, current)) return true;
            return false;
        }
    }

    internal static async ValueTask CaptureAsync<TSource, TTarget>(
        RelationshipInput<TSource> source, RelationshipInput<TTarget> target, CancellationToken token)
        where TSource : class, IStoredContract<TSource>
        where TTarget : class, IStoredContract<TTarget>
    {
        var first = source.File?.ReadLease;
        var second = target.File?.ReadLease;
        if (first is null && second is null) return;
        if (first is not null && second is not null)
        {
            // Give A→B and B→A the same acquisition order, including case variants.
            if (StringComparer.OrdinalIgnoreCase.Compare(first.Root, second.Root) > 0
                || (StringComparer.OrdinalIgnoreCase.Equals(first.Root, second.Root)
                    && StringComparer.Ordinal.Compare(first.Root, second.Root) > 0))
                (first, second) = (second, first);
        }

        await using var firstLease = first is null ? null : await first.AcquireReadAsync(token).ConfigureAwait(false);
        await using var secondLease = second is null ? null : await second.AcquireReadAsync(token).ConfigureAwait(false);
        await source.CaptureFileAsync(token).ConfigureAwait(false);
        await target.CaptureFileAsync(token).ConfigureAwait(false);
    }

    internal static async ValueTask<List<ICommittedEnvelopeSnapshot<T>>> CaptureStoreAsync<T>(
        IRelationshipFileSource<T> file, string? version, int maximumStoredBytes,
        RelationshipOptions limits, CancellationToken token)
        where T : class, IStoredContract<T>
    {
        var records = new List<ICommittedEnvelopeSnapshot<T>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var budget = new RelationshipBudget(limits);
        var remaining = limits.MaximumSnapshotBytes;
        await foreach (var identity in file.EnumerateCommittedIdentitiesAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (records.Count >= limits.MaximumObjects)
                throw new RelationshipLimitException(nameof(limits.MaximumObjects));
            if (identity.VersionTag != (string.IsNullOrWhiteSpace(version) ? "1.0.0" : version) || !seen.Add(identity.EnvelopeCacheKey))
                throw new NotSupportedException("Complete File contract migration before reading a linked snapshot.");
            budget.Add(identity.EnvelopeCacheKey);
            if (identity.Location is null) throw new InvalidDataException("A File record has no location.");
            var size = new FileInfo(identity.Location).Length;
            if (size > maximumStoredBytes)
                throw new InvalidDataException("Stored envelope exceeds the configured object size limit.");
            if (size > remaining) throw new RelationshipLimitException(nameof(limits.MaximumSnapshotBytes));
            var snapshot = await file.CaptureCommittedAsync(identity, Math.Min(remaining, maximumStoredBytes), token)
                .ConfigureAwait(false)
                ?? throw new IOException("A committed File record disappeared during relationship capture.");
            remaining -= snapshot.ByteLength;
            records.Add(snapshot);
        }
        return records;
    }
}
