// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text;
using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.Records;

internal readonly record struct Mutation(string Key, byte[]? Payload)
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal int StagedBytes => checked(8 + Utf8.GetByteCount(Key) + (Payload?.Length ?? 0));
}

/// <summary>Shared admission and staging rules. Only a definitive refusal may be retried.</summary>
public class StorageAdmissionException(string message) : ArgumentException(message);

internal interface IMutationTarget : IRecordReader
{
    int BatchRecordLimit { get; }
    int BatchByteLimit { get; }
    void ThrowIfUnavailable();
    void ValidateMutation(string key, int? length);
    StorageAdmissionException Reject(string reason);
    ValueTask CommitAsync(Mutation[] mutations, CancellationToken token);
}

// A batch owns borrowed data as soon as staging succeeds. The staged limits are
// logical mutation bytes; a provider independently bounds its on-disk encoding.
internal sealed class MutationBatch(IMutationTarget owner) : IOwnedRecordBatch, IImmutableJournalBatch
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Mutation> _mutations = new(StringComparer.Ordinal);
    private bool _completed;
    private int _bytes = 4;

    ValueTask IImmutableJournalBatch.SaveJournalAsync(string key, byte[] snapshot, CancellationToken token)
        => SaveOwnedAsync(key, snapshot, token);

    public ValueTask SaveAsync(string key, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        owner.ValidateMutation(key, payload.Length);
        return SaveOwnedAsync(key, payload.ToArray(), cancellationToken);
    }

    public ValueTask SaveOwnedAsync(string key, byte[] payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        cancellationToken.ThrowIfCancellationRequested();
        owner.ValidateMutation(key, payload.Length);
        lock (_sync) { RequireActive(); Stage(new(key, payload)); }
        return ValueTask.CompletedTask;
    }

    public async ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        owner.ValidateMutation(key, null);
        var exists = await owner.ContainsKeyAsync(key, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            RequireActive();
            if (_mutations.TryGetValue(key, out var staged)) exists = staged.Payload is not null;
            Stage(new(key, null));
        }
        return exists;
    }

    public ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        Mutation[] changes;
        lock (_sync)
        {
            RequireActive();
            _completed = true;
            changes = _mutations.Values.OrderBy(m => m.Key, StringComparer.Ordinal).ToArray();
            _mutations.Clear();
        }
        return owner.CommitAsync(changes, cancellationToken);
    }

    private void RequireActive()
    {
        owner.ThrowIfUnavailable();
        if (_completed) throw new InvalidOperationException("Batch has already completed or been disposed.");
    }

    private void Stage(Mutation mutation)
    {
        var exists = _mutations.TryGetValue(mutation.Key, out var previous);
        var bytes = checked(_bytes + mutation.StagedBytes - (exists ? previous.StagedBytes : 0));
        if (bytes > owner.BatchByteLimit || !exists && _mutations.Count >= owner.BatchRecordLimit)
            throw owner.Reject("Staged batch limit exceeded.");
        _mutations[mutation.Key] = mutation;
        _bytes = bytes;
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync) { _completed = true; _mutations.Clear(); }
        return ValueTask.CompletedTask;
    }
}
