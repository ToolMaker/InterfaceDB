// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

/// <summary>Additional restrictions for an admitted single-key update. Every
/// other lease continues to use the ordinary revision and import rules.</summary>
internal interface IUpdateSession
{
    void Validate(EncodedStoreRequest request, bool reserved);
    void Observe(EncodedStoreRequest request, EncodedStoreResponse response);
    long Reserve(long first);
    ValueTask<EncodedStoreResponse> CommitAsync(IEncodedEnvelopeStore store, EncodedStoreRequest request,
        long revision, TransportLimits limits, CancellationToken token);
}

internal sealed class UpdateSession(IConcurrentUpdate participant, UpdateDispatch dispatch) : IUpdateSession
{
    private bool _submitted;
    private int? _originalBytes;

    public void Validate(EncodedStoreRequest request, bool reserved)
    {
        bool valid = request.Command switch
        {
            EncodedStoreCommand.Get or EncodedStoreCommand.GetMany
                or EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes => true,
            EncodedStoreCommand.ReserveRevisions => !reserved && request.PageSize == 1 && request.Payload is null,
            EncodedStoreCommand.ApplyBatch => reserved && request.UpdateHeadroom is >= 0
                && request.Mutations is [{ Payload: not null } mutation] && mutation.Key == participant.Key,
            _ => false
        };
        if (!valid || _submitted)
            throw new EncodedStoreRequestRejectedException(RemoteErrorCode.InvalidRequest,
                "Only one reserved replacement of the admitted key is allowed.");
    }

    public long Reserve(long first) => participant.Reserve(first);

    public void Observe(EncodedStoreRequest request, EncodedStoreResponse response)
    {
        // Preparation excludes writes. Reuse the length already read for the
        // client's conflict check, never a caller-supplied previous size.
        if (_originalBytes.HasValue) return;
        if (request.Command == EncodedStoreCommand.Get && request.Key == participant.Key)
            _originalBytes = response.Payload?.Length;
        else if (request.Command is EncodedStoreCommand.GetMany or EncodedStoreCommand.Enumerate
            && response.Records is { } records)
        {
            foreach (var row in records)
                if (row.Key == participant.Key) { _originalBytes = row.Payload.Length; break; }
        }
    }

    public async ValueTask<EncodedStoreResponse> CommitAsync(IEncodedEnvelopeStore store, EncodedStoreRequest request,
        long revision, TransportLimits limits, CancellationToken token)
    {
        _submitted = true;
        var mutation = request.Mutations![0];
        var original = _originalBytes ?? (await store.GetAsync(participant.Key, token).ConfigureAwait(false))?.Length
            ?? throw new EncodedStoreRequestRejectedException(RemoteErrorCode.InvalidRequest,
                "A grouped replacement requires an existing record.");
        return await participant.CommitAsync(new(store, mutation, revision, mutation.Payload!.LongLength - original,
            request.UpdateHeadroom!.Value, limits, token, dispatch)).ConfigureAwait(false);
    }
}
