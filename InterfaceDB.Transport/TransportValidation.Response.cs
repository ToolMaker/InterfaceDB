// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Networking.Tcp.Protocol;

internal static partial class TransportValidation
{
    internal static void Response(EncodedStoreRequest request, EncodedStoreResponse response)
    {
        if (response is null || response.Records?.Any(record => record is null
            || record.Key is null || record.Payload is null) == true)
            throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid storage response shape.");
        bool invalid = response.AffectedCount < 0;
        switch (request.Command)
        {
            case EncodedStoreCommand.Search:
                // The only decline is a clean, empty first reply. Never reinterpret
                // a failed request or an interrupted continuation as a local search.
                invalid |= !response.Found
                    ? request.AfterKey is not null || response != new EncodedStoreResponse()
                    : response.AffectedCount != 0 || response.Records is null || response.Records.Length > request.PageSize
                        || response.Payload is not null && (request.AfterKey is not null || response.Payload.Length != 16)
                        || response.NextAfterKey is not null && (response.Records.Length == 0
                            || response.NextAfterKey != response.Records[^1].Key || response.NextAfterKey == request.AfterKey);
                break;
            case EncodedStoreCommand.ReserveRevisions:
                invalid |= response.Payload is not { Length: 16 } || response.Found
                    || response.Records is not null || response.NextAfterKey is not null || response.AffectedCount != 0;
                if (response.Payload is { Length: 16 } range)
                {
                    var first = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(range);
                    var last = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(range.AsSpan(8));
                    invalid |= first <= 0 || last < first || last - first != request.PageSize - 1;
                }
                break;
            case EncodedStoreCommand.Changes:
                invalid |= response.Records is null || response.Records.Length > request.PageSize
                    || response.Payload is null || response.Payload.Length > 100
                    || response.AffectedCount != 0 || (response.Found && (response.NextAfterKey is not null || response.Records?.Length != 0))
                    || response.Records?.Any(record => record.Payload.Length != 0) == true;
                break;
            case EncodedStoreCommand.Get:
                invalid |= response.Found != (response.Payload is not null) || response.Records is not null
                    || response.NextAfterKey is not null || response.AffectedCount != 0;
                break;
            case EncodedStoreCommand.GetMany:
            case EncodedStoreCommand.Enumerate:
                invalid |= response.Records is null || response.Payload is not null || response.Found || response.AffectedCount != 0;
                if (request.Command == EncodedStoreCommand.GetMany)
                {
                    invalid |= response.NextAfterKey is not null || response.Records?.Length > request.Keys!.Length;
                    if (response.Records is not null && !IsOrderedSubset(request.Keys!, response.Records))
                    {
                        // An out-of-order provider is legal. Retain the full
                        // multiplicity check without grouping the common path.
                        var remaining = new Dictionary<string, int>(request.Keys!.Length, StringComparer.Ordinal);
                        foreach (var key in request.Keys) remaining[key] = remaining.GetValueOrDefault(key) + 1;
                        foreach (var record in response.Records)
                        {
                            if (!remaining.TryGetValue(record.Key, out var count) || count == 0) invalid = true;
                            else remaining[record.Key] = count - 1;
                        }
                    }
                }
                else
                {
                    invalid |= response.Records?.Length > request.PageSize;
                    var previous = request.AfterKey;
                    foreach (var record in response.Records ?? [])
                    {
                        if (previous is not null && StringComparer.Ordinal.Compare(previous, record.Key) >= 0) invalid = true;
                        previous = record.Key;
                    }
                    if (response.NextAfterKey is not null)
                        invalid |= response.Records is not { Length: > 0 }
                            || response.NextAfterKey != response.Records[^1].Key;
                }
                break;
            case EncodedStoreCommand.Put:
                invalid |= response.Found || response.AffectedCount != 1;
                goto default;
            case EncodedStoreCommand.Delete:
                invalid |= response.AffectedCount != (response.Found ? 1 : 0);
                goto default;
            case EncodedStoreCommand.CommitRecords:
            case EncodedStoreCommand.CommitTombstones:
                // Acknowledgements include only the readable projection of each upsert, in request order.
                invalid |= response.Found || response.Payload is not null || response.NextAfterKey is not null
                    || response.AffectedCount != request.Mutations!.Length || response.Records is null;
                var index = 0;
                foreach (var item in request.Mutations!)
                {
                    if (item.Payload is null) continue;
                    if (response.Records is null || index >= response.Records.Length
                        || response.Records[index++].Key != item.Key) { invalid = true; break; }
                }
                invalid |= response.Records?.Length != index;
                break;
            case EncodedStoreCommand.ApplyBatch:
                invalid |= response.Found || response.AffectedCount > request.Mutations!.Length
                    || response.AffectedCount < request.Mutations.Count(mutation => mutation.Payload is not null);
                goto default;
            case EncodedStoreCommand.Checkpoint:
            case EncodedStoreCommand.Ping:
                invalid |= response.Found || response.AffectedCount != 0;
                goto default;
            default:
                invalid |= response.Payload is not null || response.Records is not null || response.NextAfterKey is not null;
                break;
        }
        if (invalid) throw new RemoteStoreException(RemoteErrorCode.ProtocolError, "Invalid storage response shape.");
    }

    private static bool IsOrderedSubset(string[] keys, EncodedRecord[] records)
    {
        var next = 0;
        foreach (var record in records)
        {
            while (next < keys.Length && keys[next] != record.Key) next++;
            if (next == keys.Length) return false;
            next++;
        }
        return true;
    }
}
