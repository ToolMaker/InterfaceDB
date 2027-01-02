// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp;

/// <summary>
/// Borrowed view: the server derives a partition solely from the server-approved access policy.
/// No client key, cursor, alias, payload or claimed parent identifier can escape that partition.
/// </summary>
internal sealed class ScopedEncodedStore : IEncodedEnvelopeStore
{
    internal const int PrefixBytes = 71;
    internal const string ChangeJournalPrefix = "\u0001idb-changes:";
    private static readonly SearchValues<char> UpperHexChars = SearchValues.Create("0123456789ABCDEF");
    private readonly IEncodedEnvelopeStore _inner;
    private readonly string _prefix;

    private readonly PartitionKeyTraversal? _traversal;

    internal ScopedEncodedStore(IEncodedEnvelopeStore inner, DataAccessScope scope, PartitionKeyTraversal? traversal = null)
    {
        _traversal = traversal;
        _inner = inner;
        _prefix = scope.Partition;
    }

    internal static bool IsCanonicalPartition(ReadOnlySpan<char> prefix) =>
        prefix.Length == PrefixBytes
        && prefix.StartsWith("idbp1.")
        && prefix[PrefixBytes - 1] == '.'
        && prefix.Slice(6, 64).IndexOfAnyExcept(UpperHexChars) < 0;

    internal static bool TryGetPrefix(string physicalKey, out string prefix)
    {
        if (HasPartitionPrefix(physicalKey))
        {
            prefix = physicalKey[..PrefixBytes];
            return true;
        }
        prefix = "";
        return false;
    }

    private static bool HasPartitionPrefix(string key) => key.Length > PrefixBytes
        && key.StartsWith("idbp1.", StringComparison.Ordinal)
        && key[PrefixBytes - 1] == '.'
        && key.AsSpan(6, 64).IndexOfAnyExcept(UpperHexChars) < 0;

    public EncodedStoreCapabilities Capabilities => _inner.Capabilities;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private string Scope(string key) => string.Concat(_prefix, key);
    private string Unscope(string key)
    {
        if (!key.StartsWith(_prefix, StringComparison.Ordinal))
            throw new InvalidDataException("The physical provider returned a record outside the authenticated partition.");
        return key[_prefix.Length..];
    }

    private string[]? ScopeKeys(string[]? keys)
    {
        if (keys is null) return null;
        var mapped = new string[keys.Length];
        for (int i = 0; i < keys.Length; i++) mapped[i] = Scope(keys[i]);
        return mapped;
    }

    private EncodedMutation[]? ScopeMutations(EncodedMutation[]? mutations)
    {
        if (mutations is null) return null;
        var mapped = new EncodedMutation[mutations.Length];
        for (int i = 0; i < mutations.Length; i++)
        {
            var m = mutations[i];
            mapped[i] = m with { Key = Scope(m.Key) };
        }
        return mapped;
    }

    private EncodedRecord[]? UnscopeRecords(EncodedRecord[]? records)
    {
        if (records is null) return null;
        if (records.Length == 0) return [];
        var mapped = new EncodedRecord[records.Length];
        for (int i = 0; i < records.Length; i++)
        {
            var r = records[i];
            mapped[i] = r with { Key = Unscope(r.Key) };
        }
        return mapped;
    }

    public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
    {
        if (_traversal is not null)
        {
            if (request.Command == EncodedStoreCommand.Enumerate)
                return WalkAsync(_traversal, request, cancellationToken);
            _traversal.Clear();
        }
        return ExecuteScopedAsync(request, cancellationToken);
    }

    // The host serializes requests for this lease. A new cursor or interrupted
    // request discards the walk, including a page cut short by the frame budget.
    private async ValueTask<EncodedStoreResponse> WalkAsync(PartitionKeyTraversal traversal,
        EncodedStoreRequest request, CancellationToken token)
    {
        if (request.AfterKey is null || request.AfterKey != traversal.NextAfterKey) traversal.Clear();
        try
        {
            var result = await ExecuteScopedAsync(request, token).ConfigureAwait(false);
            if (result.NextAfterKey is null) traversal.Clear();
            else traversal.NextAfterKey = result.NextAfterKey;
            return result;
        }
        catch
        {
            traversal.Clear();
            throw;
        }
    }

    private async ValueTask<EncodedStoreResponse> ExecuteScopedAsync(EncodedStoreRequest request, CancellationToken cancellationToken)
    {
        if (_prefix.Length == 0)
            return await ExecuteUnpartitionedAsync(request, cancellationToken).ConfigureAwait(false);
        // The host has already applied frame, operation-shape and capability validation.
        if (request.Command == EncodedStoreCommand.Enumerate)
        {
            var response = await _inner.ExecuteAsync(request with
            {
                UnpartitionedOnly = false,
                Traversal = _traversal,
                Partition = _prefix,
                AfterKey = request.AfterKey is null ? _prefix : Scope(request.AfterKey)
            }, cancellationToken).ConfigureAwait(false);
            var source = response.Records;
            EncodedRecord[] records;
            if (source is null || source.Length == 0)
            {
                records = [];
            }
            else
            {
                int count = 0;
                while (count < source.Length && source[count].Key.StartsWith(_prefix, StringComparison.Ordinal))
                    count++;
                if (count == 0) records = [];
                else
                {
                    records = new EncodedRecord[count];
                    for (int i = 0; i < count; i++)
                    {
                        var r = source[i];
                        records[i] = r with { Key = r.Key[_prefix.Length..] };
                    }
                }
            }
            return response with
            {
                Records = records,
                NextAfterKey = records.Length > 0 && response.NextAfterKey is { } next
                    && next.StartsWith(_prefix, StringComparison.Ordinal) ? next[_prefix.Length..] : null
            };
        }
        var mapped = request with
        {
            UnpartitionedOnly = false,
            Partition = _prefix,
            Key = request.Key is null ? null : Scope(request.Key),
            Keys = ScopeKeys(request.Keys),
            Mutations = ScopeMutations(request.Mutations)
        };
        var result = await _inner.ExecuteAsync(mapped, cancellationToken).ConfigureAwait(false);
        return result.Records is null ? result : result with { Records = UnscopeRecords(result.Records) };
    }

    // This view is the transport boundary for every provider. The underlying store remains
    // available to trusted offline migrations that must enumerate all physical partitions.
    internal static bool IsUnpartitioned(string key) => !HasPartitionPrefix(key)
        && !key.StartsWith(ChangeJournalPrefix, StringComparison.Ordinal);

    private async ValueTask<EncodedStoreResponse> ExecuteUnpartitionedAsync(
        EncodedStoreRequest request, CancellationToken token)
    {
        var unpartitionedOnly = request.Command == EncodedStoreCommand.Enumerate;
        if (request.Partition.Length != 0 || request.UnpartitionedOnly != unpartitionedOnly
            || request.Traversal != (unpartitionedOnly ? _traversal : null)
            || request.Keys is not null || request.Mutations is not null)
        {
            request = request with
            {
                Partition = "",
                UnpartitionedOnly = unpartitionedOnly,
                Traversal = unpartitionedOnly ? _traversal : null,
                Keys = request.Keys?.ToArray(),
                Mutations = request.Mutations?.ToArray()
            };
        }
        if (request.Key is { } key && !IsUnpartitioned(key))
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.InvalidRequest,
                "The partition and change-journal namespaces are reserved.");
        if (request.Keys is { } keys)
        {
            for (int i = 0; i < keys.Length; i++)
                if (!IsUnpartitioned(keys[i]))
                    throw new EncodedStoreRequestRejectedException(RemoteErrorCode.InvalidRequest,
                        "The partition and change-journal namespaces are reserved.");
        }
        if (request.Mutations is { } mutations)
        {
            for (int i = 0; i < mutations.Length; i++)
                if (!IsUnpartitioned(mutations[i].Key))
                    throw new EncodedStoreRequestRejectedException(RemoteErrorCode.InvalidRequest,
                        "The partition and change-journal namespaces are reserved.");
        }

        if (request.Command == EncodedStoreCommand.Enumerate)
        {
            string? after = request.AfterKey;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var pageRequest = after == request.AfterKey ? request : request with { AfterKey = after };
                var response = await _inner.ExecuteAsync(pageRequest, token).ConfigureAwait(false);
                // Validate before filtering: filtering must not conceal a malformed provider page
                // or allow a non-advancing continuation to keep the session in this loop.
                TransportValidation.Response(pageRequest, response);
                var source = response.Records!;
                int visibleCount = 0;
                for (int i = 0; i < source.Length; i++)
                    if (IsUnpartitioned(source[i].Key)) visibleCount++;
                EncodedRecord[] records;
                if (visibleCount == source.Length) records = source;
                else if (visibleCount == 0) records = [];
                else
                {
                    records = new EncodedRecord[visibleCount];
                    int dst = 0;
                    for (int i = 0; i < source.Length; i++)
                        if (IsUnpartitioned(source[i].Key)) records[dst++] = source[i];
                }
                if (records.Length > 0 || response.NextAfterKey is null)
                    return response with
                    {
                        Records = records,
                        NextAfterKey = records.Length > 0 && response.NextAfterKey is not null ? records[^1].Key : null
                    };
                after = response.NextAfterKey;
            }
        }

        var result = await _inner.ExecuteAsync(request, token).ConfigureAwait(false);
        if (result?.Records is { } resultRecords)
        {
            for (int i = 0; i < resultRecords.Length; i++)
                if (!IsUnpartitioned(resultRecords[i].Key))
                    throw new RemoteStoreException(RemoteErrorCode.ProtocolError,
                        "The provider returned a record outside the approved data scope.");
        }
        return result!;
    }
}
