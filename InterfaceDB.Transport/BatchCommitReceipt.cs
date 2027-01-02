// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

/// <summary>Exact, opaque writes. The journal and every supplied byte commit together.
/// Only a direct registration can attest the batch. A transforming decorator must
/// keep the ordinary acknowledgement and change-feed refresh.</summary>
internal interface IExactBatchJournal
{
    bool SupportsCommitCursors { get; }
}

/// <summary>The cursors on either side of a single successful journal transaction.
/// Not a change feed, a sync cursor, a credential or a record identifier.</summary>
internal sealed record BatchCommitReceipt(string Before, string After)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal const int MaximumBytes = 203;
    internal const EncodedStoreCapabilities Required = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.Enumerate
        | EncodedStoreCapabilities.GetMany | EncodedStoreCapabilities.AtomicBatch
        | EncodedStoreCapabilities.Write | EncodedStoreCapabilities.ReserveRevisions | EncodedStoreCapabilities.DurableCommits;

    internal static bool Eligible(EncodedStoreRequest request) => request is
        { Command: EncodedStoreCommand.ApplyBatch, Mutations: { Length: > 1 } rows }
        && Array.TrueForAll(rows, static row => row.Payload is not null);

    // The version and two lengths are independent of the storage provider's cursor syntax.
    internal byte[] Encode()
    {
        int left = StrictUtf8.GetByteCount(Before), right = StrictUtf8.GetByteCount(After);
        if (left is < 1 or > 100 || right is < 1 or > 100 || Before == After
            || string.IsNullOrWhiteSpace(Before) || string.IsNullOrWhiteSpace(After))
            throw Invalid();
        var bytes = new byte[3 + left + right];
        bytes[0] = 1;
        bytes[1] = (byte)left;
        bytes[2] = (byte)right;
        StrictUtf8.GetBytes(Before, bytes.AsSpan(3));
        StrictUtf8.GetBytes(After, bytes.AsSpan(3 + left));
        return bytes;
    }

    internal static BatchCommitReceipt Read(byte[] bytes, int keyLimit)
    {
        var max = Math.Min(keyLimit, 100);
        if (bytes.Length < 5 || bytes[0] != 1 || bytes[1] == 0 || bytes[2] == 0
            || bytes[1] > max || bytes[2] > max || bytes.Length != 3 + bytes[1] + bytes[2])
            throw Invalid();
        try
        {
            var before = StrictUtf8.GetString(bytes, 3, bytes[1]);
            var after = StrictUtf8.GetString(bytes, 3 + bytes[1], bytes[2]);
            if (string.IsNullOrWhiteSpace(before) || string.IsNullOrWhiteSpace(after) || before == after)
                throw Invalid();
            return new(before, after);
        }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    private static RemoteStoreException Invalid() => new(RemoteErrorCode.ProtocolError, "Invalid commit cursor receipt.");
}
