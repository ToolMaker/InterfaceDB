// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Buffers.Binary;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

/// <summary>Opaque engine state. Identifiers for accounting are non-reversible scope fingerprints.</summary>
public sealed class PageWindow
{
    internal PageWindow(string principal, string store, string binding, PageChoice choice,
        IndexHit[] hits, OrderedIndexEntry? boundary, PageView? view, VectorPrecision? precision,
        OrderedIndexEntry? first, PageCheckpoints? checkpoints, int[]? pageEnds)
    {
        Id = Guid.NewGuid();
        Principal = principal;
        Store = store;
        Binding = binding;
        Traversal = choice.Delivery.Traversal;
        Strategy = choice.Name;
        Results = hits;
        Boundary = boundary;
        View = view;
        Precision = precision;
        First = first;
        Checkpoints = checkpoints;
        PageEnds = pageEnds;
        HitCount = Math.Max(1, hits.Length + (checkpoints?.Boundaries.Length ?? 0)
            + (boundary is null ? 0 : 1) + (first is null || ReferenceEquals(first, boundary) ? 0 : 1));
        long size = 768 + (pageEnds is null ? 0L : 32L + sizeof(int) * (long)pageEnds.Length);
        foreach (var hit in hits)
            size += 176L + 2L * hit.Key.Length + 96L * hit.Matches.Count;
        if (boundary is not null) size += EntrySize(boundary);
        if (first is not null && !ReferenceEquals(first, boundary)) size += EntrySize(first);
        if (checkpoints is not null)
            foreach (var entry in checkpoints.Boundaries) size += EntrySize(entry);
        EstimatedBytes = size;

        static long EntrySize(OrderedIndexEntry entry)
        {
            long bytes = 128 + 2L * entry.Key.Length;
            foreach (var value in entry.Values) bytes += value is string s ? 32 + 2L * s.Length : 40;
            return bytes;
        }
    }

    public Guid Id { get; }
    public string Principal { get; }
    public string Store { get; }
    public int HitCount { get; }
    public long EstimatedBytes { get; }
    internal string Binding { get; }
    internal PageTraversal Traversal { get; }
    internal string Strategy { get; }
    internal IndexHit[] Results { get; }
    internal OrderedIndexEntry? Boundary { get; }
    internal OrderedIndexEntry? First { get; }
    internal PageCheckpoints? Checkpoints { get; }
    internal int[]? PageEnds { get; }
    internal PageView? View { get; }
    internal VectorPrecision? Precision { get; }
    public override string ToString() => "Query window";
}

internal sealed record PageCheckpoints(OrderedIndexEntry[] Boundaries, int Matches);
internal readonly record struct PageView(long Generation, long? Publication);

// Process-local authenticated bookmarks. No result, identity, query value, key or credential is in the handle.
internal static class PageToken
{
    private static readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);

    internal static string Encode(Guid id, int position)
    {
        Span<byte> token = stackalloc byte[52];
        id.TryWriteBytes(token);
        BinaryPrimitives.WriteInt32LittleEndian(token[16..], position);
        HMACSHA256.HashData(Secret, token[..20], token[20..]);
        return Convert.ToBase64String(token).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static (Guid Id, int Position) Decode(string value)
    {
        Span<byte> token = stackalloc byte[52];
        Span<byte> signature = stackalloc byte[32];
        if (value.Length != 70 || !Convert.TryFromBase64String(value.Replace('-', '+').Replace('_', '/') + "==",
            token, out var written) || written != token.Length) throw new QueryContinuationException(ContinuationFailure.Invalid);
        HMACSHA256.HashData(Secret, token[..20], signature);
        if (!CryptographicOperations.FixedTimeEquals(signature, token[20..]))
            throw new QueryContinuationException(ContinuationFailure.Invalid);
        var id = new Guid(token[..16]);
        var position = BinaryPrimitives.ReadInt32LittleEndian(token[16..]);
        if (position < 0 || value != Encode(id, position)) throw new QueryContinuationException(ContinuationFailure.Invalid);
        return (id, position);
    }
}
