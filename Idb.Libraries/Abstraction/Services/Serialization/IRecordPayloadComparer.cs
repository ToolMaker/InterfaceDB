// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>
/// Compare an existing, nonempty encoded envelope under its writer guard. The
/// provider must validate the entire stored record as for GetAsync, throw on a
/// missing key and never retain or modify the caller's comparison buffer.
/// </summary>
internal interface IRecordPayloadComparer
{
    ValueTask<bool> MatchesPayloadAsync(string key, byte[] candidate, CancellationToken token);
}

internal static class RecordPayloadComparison
{
    internal static async ValueTask<bool> MatchesAsync(IRecordReader reader, string key, byte[] candidate, CancellationToken token)
    {
        if (reader is IRecordPayloadComparer comparer)
            return await comparer.MatchesPayloadAsync(key, candidate, token).ConfigureAwait(false);

        var bytes = await reader.GetAsync(key, token).ConfigureAwait(false) ?? throw Missing();
        return bytes.AsSpan().SequenceEqual(candidate);
    }

    internal static InvalidDataException Missing() => new("The committed record is missing during update.");
}

// Ordinary reads return the actual bytes, optionally reusing a verified caller
// buffer. A comparison needs only to know if that buffer matched. On a difference
// no bytes are returned to the private comparison caller. Missing keys stay null.
internal readonly struct RecordPayloadRead
{
    internal byte[]? Candidate { get; }
    internal bool CompareOnly { get; }

    internal RecordPayloadRead(byte[]? candidate) => Candidate = candidate;
    private RecordPayloadRead(byte[] candidate, bool compareOnly)
    {
        ArgumentOutOfRangeException.ThrowIfZero(candidate.Length);
        Candidate = candidate;
        CompareOnly = compareOnly;
    }

    internal static RecordPayloadRead Compare(byte[] candidate) => new(candidate, compareOnly: true);

    internal byte[] Capture(ReadOnlySpan<byte> stored)
    {
        if (Candidate is not null && stored.SequenceEqual(Candidate)) return Candidate;
        return CompareOnly ? [] : stored.ToArray();
    }

    internal bool Matched(byte[]? result)
    {
        if (!CompareOnly) throw new InvalidOperationException("A comparison read is required.");
        if (result is null) throw RecordPayloadComparison.Missing();
        return ReferenceEquals(result, Candidate);
    }
}
