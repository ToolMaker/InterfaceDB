using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.PubSub;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Transport.Repositories;

/// <summary>One bounded current-state snapshot, protected by one exclusive remote session.</summary>
internal sealed partial class RemoteEnvelopeRepository<TContract> :
    IEnvelopeRepository<TContract>, IEnvelopeRepositoryInitializationStream<TContract>,
    IReaderAndWriter<TContract>, IObjectReader<TContract>, IObjectWriter<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private const string ClockKey = RepositoryRevisionStore.ClockKey;
    private readonly TcpRepositoryOptions<TContract> _options;
    private readonly IEncodedEnvelopeStore _store;
    private readonly EncodedEnvelopeSerializer<TContract> _codec;
    private readonly bool _serializerConsumesContext;
    private readonly IEnvelopeLifecycle<TContract> _lifecycle;
    private readonly IEnvelopeStorageIdentityFactory<TContract> _identity;
    private readonly Dictionary<string, byte[]> _payloads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IObjectEnvelope<TContract>> _envelopes = new(StringComparer.Ordinal);
    private readonly SnapshotClock _clock = new();
    private readonly Func<string, CancellationToken, ValueTask<TContract?>> _readFresh;
    private readonly IObjectSerializer<TContract> _serializer;
    private EnvelopeWriteCoordinator<TContract>? _revisions;
    private EnvelopeWriteCoordinator<TContract> Revisions => _revisions ??= new(_clock, _serializer, _lifecycle, contextFactory: Context);
    private readonly bool _validateIndexGetters;
    private readonly string? _snapshotCursor;
    private RepositoryKeyDirectory? _directory;
    private bool _initialized;

    internal RemoteEnvelopeRepository(TcpRepositoryOptions<TContract> options, IEncodedEnvelopeStore store,
        IObjectSerializer<TContract> serializer, IEnvelopeLifecycle<TContract> lifecycle,
        IEnvelopeStorageIdentityFactory<TContract> identity, Func<string, CancellationToken, ValueTask<TContract?>> readFresh,
        RepositoryKeyDirectory? directory = null, string? snapshotCursor = null, bool validateIndexGetters = false)
    {
        _readFresh = readFresh; _options = options; _store = store; _lifecycle = lifecycle; _identity = identity;
        _serializerConsumesContext = serializer is IContextualObjectSerializer<TContract>;
        _codec = new(serializer, Math.Min(options.StoragePolicy.MaximumStoredObjectBytes,
            options.Connection.Limits.MaximumPayloadBytes));
        _serializer = serializer;
        _directory = directory;
        _snapshotCursor = snapshotCursor;
        _validateIndexGetters = validateIndexGetters;
    }

    public IReaderAndWriter<TContract> ReaderAndWriter => this;
    public IObjectReader<TContract> Reader => this;
    public IObjectWriter<TContract> Writer => this;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        try
        {
            var limits = _options.Connection.Limits;
            var cursor = _snapshotCursor;
            HashSet<string>? changes = null;
            if (_directory is not null && cursor is null)
                (cursor, changes) = await _directory.RefreshAsync(_store, limits, cancellationToken).ConfigureAwait(false);
            if (cursor is null) _directory = null;
            if (changes is null)
            {
                _directory?.Clear();
                _clock.Floor = await ReadSnapshotAsync(_options, _store, _payloads, cancellationToken).ConfigureAwait(false) ?? 0;
            }
            else await ReadChangesAsync(changes, cancellationToken).ConfigureAwait(false);
            foreach (var entry in _payloads)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var envelope = Validate(entry.Key);
                _directory?.Add(entry.Key, entry.Value.Length, envelope.RevisionTimestampUtcMicroseconds);
            }
            _directory?.Complete(cursor!, limits);
            _initialized = true;
        }
        catch
        {
            _directory?.Clear();
            throw;
        }
    }

    private IObjectEnvelope<TContract> Validate(string key)
    {
        var envelope = Materialize(key);
        if (_options.RecordProjection is not null)
            _clock.Floor = Math.Max(_clock.Floor, envelope.RevisionTimestampUtcMicroseconds);
        if (envelope.RevisionTimestampUtcMicroseconds <= 0 || envelope.RevisionTimestampUtcMicroseconds > _clock.Floor)
            throw new InvalidDataException("The record revision is not covered by the durable repository clock.");
        return envelope;
    }

    internal static async ValueTask<long?> ReadSnapshotAsync(TcpRepositoryOptions<TContract> options,
        IEncodedEnvelopeStore store, Dictionary<string, byte[]> payloads, CancellationToken cancellationToken)
    {
        long? floor = null;
        string? after = null;
        long bytes = 0;
        do
        {
            var page = await store.EnumerateAsync(Math.Min(256, options.Connection.Limits.MaximumPageItems), after, cancellationToken).ConfigureAwait(false);
            foreach (var record in page.Records ?? [])
            {
                bytes = checked(bytes + record.Payload.Length);
                if (bytes > options.MaximumSnapshotBytes) throw new InvalidDataException("The remote snapshot exceeds its byte limit.");
                if (record.Key == ClockKey)
                {
                    if (options.RecordProjection is not null) throw new InvalidDataException("Unexpected private clock in a record view.");
                    if (floor.HasValue) throw new InvalidDataException("Duplicate remote revision clock.");
                    floor = RepositoryRevisionStore.DecodeClock(record.Payload);
                    continue;
                }
                if (payloads.Count >= options.MaximumSnapshotRecords || !payloads.TryAdd(record.Key, record.Payload))
                    throw new InvalidDataException("The remote snapshot exceeds its record limit or contains duplicate keys.");
            }
            if (page.NextAfterKey is { } next && (after is not null && StringComparer.Ordinal.Compare(next, after) <= 0))
                throw new InvalidDataException("The remote enumeration cursor did not advance.");
            after = page.NextAfterKey;
        } while (after is not null);
        return floor;
    }

    private IObjectEnvelope<TContract> Materialize(string key)
    {
        if (_envelopes.TryGetValue(key, out var cached)) return cached;
        var envelope = _options.RecordProjection is { } projection ? DecodeView(projection, key, _payloads[key])
            : _codec.Deserialize(key, _payloads[key], Context(key));
        if (envelope.VersionTag != _options.Contract.ActiveVersion)
            throw new InvalidDataException("A stored envelope baseline differs from the configured contract.");
        envelope.Location = key;
        envelope.State = StorageObjectState.Active;
        _ = _lifecycle.Unwrap(envelope);
        _envelopes.Add(key, envelope);
        return envelope;
    }

    private IObjectEnvelope<TContract> DecodeView(ITcpRecordProjection<TContract> projection, string key, byte[] payload)
    {
        var reference = TcpRecordProtocol.Reference(key, payload);
        ReadOnlyMemory<byte> fields = payload.AsMemory(sizeof(long));
        var sync = _options.RecordSync;
        var receipt = sync is null ? default : RecordReceipt.Read(ref fields);
        var item = receipt.Deleted ? sync!.DecodeId(fields) : projection.DecodeView(fields);
        if (item is null || item.Envelope is not null || !_options.RuntimeTypes.Contains(item.GetType()))
            throw new InvalidDataException("A record view needs a detached, enrolled implementation.");
        StoredContractEnvelopeAccessor<TContract>.ValidateType(item);
        return new FileObjectEnvelope<TContract>(_options.Contract)
        {
            EnvelopeCacheKey = reference.RecordId, RevisionTimestampUtcMicroseconds = reference.Revision,
            VersionTag = _options.Contract.ActiveVersion!, ImplementationTypeName = item.GetType().AssemblyQualifiedName,
            ObjectInstance = item, State = StorageObjectState.Active, Location = key, ExtensionMetadata = sync?.Write(receipt)
        };
    }

    // Field encryption has its own lifecycle context factory. Only whole-envelope
    // serializers that consume associated data need this per-record hash.
    private byte[] Context(string key) => _serializerConsumesContext
        ? StorageEncryptionContext.Create(_options.Contract, "tcp-repository-v1:" + _options.Connection.StoreAlias, key)
        : [];
    private bool Multiple => _identity.ObjectCardinality == StorageObjectCardinality.Multiple;
    private bool Contains(string key) => _directory?.Contains(key) ?? _payloads.ContainsKey(key);
    private bool Matches(string physical, string logical) => RepositoryKeyDirectory.Matches(physical, logical, Multiple);

    public bool Exists(string storageKey) => _directory?.Matches(storageKey, Multiple).Any()
        ?? _payloads.Keys.Any(key => Matches(key, storageKey));
    public bool TryGet(string storageKey, out IReadOnlyList<IObjectEnvelope<TContract>> envelopes)
    {
        envelopes = _payloads.Keys.Where(key => Matches(key, storageKey)).Select(Materialize).ToArray();
        return envelopes.Count > 0;
    }

    public async ValueTask<IObjectEnvelope<TContract>?> GetPhysicalAsync(string physicalStorageKey, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (_payloads.ContainsKey(physicalStorageKey)) return Materialize(physicalStorageKey);
        if (_directory is null || !_directory.TryGet(physicalStorageKey, out var prior)) return null;
        return await FetchVerifiedAsync(physicalStorageKey, prior, cancellationToken).ConfigureAwait(false);
    }
    public async IAsyncEnumerable<IObjectEnvelope<TContract>> GetAsync(string storageKey,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var keys = _directory?.Matches(storageKey, Multiple) ?? _payloads.Keys.Where(key => Matches(key, storageKey));
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return (await GetPhysicalAsync(key, cancellationToken).ConfigureAwait(false))!;
        }
    }
    public async IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        foreach (var key in _payloads.Keys)
        { cancellationToken.ThrowIfCancellationRequested(); yield return Materialize(key); }
    }
    public IAsyncEnumerable<IObjectEnvelope<TContract>> InitializeAndEnumerateAsync(CancellationToken cancellationToken = default)
        => EnumerateAsync(cancellationToken);
    public async IAsyncEnumerable<IObjectEnvelope<TContract>> EnumerateByImplementationTypeAsync<TImplementation>(
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where TImplementation : class, TContract
    {
        await foreach (var envelope in EnumerateAsync(cancellationToken).ConfigureAwait(false))
            if (envelope.ObjectInstance is TImplementation) yield return envelope;
    }

    public async ValueTask<TContract> WriteAsync(TContract contractInstance, CancellationToken cancellationToken = default)
        => (await WriteManyAsync([contractInstance], cancellationToken).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<TContract>> WriteManyAsync(IEnumerable<TContract> contractInstances,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstances);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var inputs = contractInstances.Take(_options.Connection.Limits.MaximumBatchItems).ToArray();
        // One slot is reserved for the durable clock. Never split a requested batch silently.
        if (inputs.Length >= _options.Connection.Limits.MaximumBatchItems)
            throw new ArgumentException("The batch exceeds the negotiated limit including repository metadata.");
        if (inputs.Length == 0) return [];
        if (_validateIndexGetters)
            foreach (var input in inputs) SearchIndexManager<TContract>.ValidateIndexGetters(input);
        var imported = inputs.Max(input => EnvelopeWriteCoordinator<TContract>.ImportedRevision(input?.Envelope));
        var projection = _options.RecordProjection;
        if (projection is not null && imported > 0)
            throw new NotSupportedException("Record access does not permit remote imports.");
        byte[]? importPayload = null;
        if (imported > 0) { importPayload = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(importPayload, imported); }
        var reservation = await _store.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions,
            PageSize = inputs.Length, Payload = importPayload }, cancellationToken).ConfigureAwait(false);
        _clock.Reserve(reservation.Payload ?? throw new InvalidDataException("Missing revision reservation."));
        var candidates = new List<IObjectEnvelope<TContract>>(inputs.Length);
        var mutations = new List<EncodedMutation>(inputs.Length + 1);
        var command = projection is null ? EncodedStoreCommand.ApplyBatch : EncodedStoreCommand.CommitRecords;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < inputs.Length; index++)
        {
            var input = inputs[index] ?? throw new ArgumentException("A batch entity is null.");
            if (input.Envelope?.State == StorageObjectState.Deleted)
                throw new InvalidOperationException("A deleted entity cannot be saved again.");
            var inserting = input.Envelope is null || string.IsNullOrWhiteSpace(input.Envelope.EnvelopeCacheKey);
            var staging = inserting ? _lifecycle as IStagedEnvelopeLifecycle<TContract> : null;
            var candidate = staging?.Stage(input) ?? await _lifecycle.WrapAsync(input).ConfigureAwait(false);
            if (inserting && _identity.ObjectCardinality == StorageObjectCardinality.Multiple)
            {
                var logical = candidate.EnvelopeCacheKey;
                var suffix = 0;
                do { candidate.EnvelopeCacheKey = logical + "-" + suffix++.ToString(CultureInfo.InvariantCulture); }
                while (Contains(candidate.EnvelopeCacheKey) || keys.Contains(candidate.EnvelopeCacheKey));
            }
            var key = candidate.EnvelopeCacheKey;
            if (key == ClockKey || !keys.Add(key)) throw new ArgumentException("Reserved or duplicate physical key.");
            staging?.Seal(candidate);
            candidate.Location = key;
            candidate.ImplementationTypeName = input.GetType().AssemblyQualifiedName;
            candidate.State = StorageObjectState.Active;
            var current = await RevisionForMutationAsync(key, cancellationToken).ConfigureAwait(false);
            var expected = candidate.RevisionTimestampUtcMicroseconds;
            candidate = await PrepareAsync(candidate, inserting, current, cancellationToken).ConfigureAwait(false);
            var receipt = _options.RecordSync?.Read(candidate.ExtensionMetadata);
            if (receipt is { Deleted: true })
            {
                if (inputs.Length != 1) throw new NotSupportedException("Synchronize one deletion at a time.");
                command = EncodedStoreCommand.CommitTombstones;
            }
            var payload = projection is null ? _codec.Serialize(key, candidate, Context(key))
                : receipt is { Deleted: true } ? _options.RecordSync!.EncodeId(candidate.ObjectInstance!)
                : projection.EncodeEdit(candidate.ObjectInstance!) ?? throw new InvalidDataException("An edit payload is required.");
            if (receipt is { } stamp) payload = stamp.Attach(payload);
            candidates.Add(candidate);
            mutations.Add(new(key, payload) { ExpectedRevision = projection is null ? null : expected });
        }
        // Do not commit a state that this repository cannot read on its next operation.
        var recordCount = _directory?.Count ?? _payloads.Count;
        var snapshotBytes = checked((projection is null ? 16L : 0L)
            + (_directory?.Bytes ?? _payloads.Values.Sum(payload => (long)payload.Length)));
        foreach (var mutation in mutations)
        {
            if (_directory is not null && _directory.TryGet(mutation.Key, out var prior)) snapshotBytes -= prior.Bytes;
            else if (_payloads.TryGetValue(mutation.Key, out var payload)) snapshotBytes -= payload.Length;
            else recordCount++;
            if (projection is null) snapshotBytes = checked(snapshotBytes + mutation.Payload!.Length);
        }
        if (recordCount > _options.MaximumSnapshotRecords || snapshotBytes > _options.MaximumSnapshotBytes)
            throw new InvalidDataException("The write would exceed the repository snapshot limit.");
        // Read-only and normalized fields can change the reply size. The host checks the actual
        // projected size before committing. This optional client limit can only restrict a write.
        var budget = projection is null ? null : new byte[sizeof(long)];
        if (budget is not null) BinaryPrimitives.WriteInt64LittleEndian(budget, _options.MaximumSnapshotBytes - snapshotBytes);
        // The server commits its reserved clock atomically with these records.
        EncodedRecord[]? accepted = null;
        try
        {
            var result = await _store.ExecuteAsync(new()
            {
                Command = command, Payload = budget,
                Mutations = mutations.ToArray()
            }, cancellationToken).ConfigureAwait(false);
            if (projection is not null)
            {
                // Decode the entire acknowledgement before assigning any new token to a caller.
                // Failure after dispatch must be reconciled, never retried as a rejected edit.
                try
                {
                    accepted = result.Records!;
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        var view = DecodeView(projection, accepted[i].Key, accepted[i].Payload);
                        if (view.EnvelopeCacheKey != candidates[i].EnvelopeCacheKey
                            || view.RevisionTimestampUtcMicroseconds != candidates[i].RevisionTimestampUtcMicroseconds)
                            throw new InvalidDataException("Unexpected record acknowledgement.");
                        candidates[i] = view;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { throw new RemoteCommitOutcomeUnknownException(new InvalidDataException("Invalid record acknowledgement.")); }
            }
        }
        catch (RemoteCommitOutcomeUnknownException exception)
        {
            throw new RemoteRepositoryCommitOutcomeUnknownException(candidates.ToDictionary(
                candidate => candidate.EnvelopeCacheKey, candidate => (long?)candidate.RevisionTimestampUtcMicroseconds), exception);
        }
        var saved = new TContract[inputs.Length];
        for (var index = 0; index < inputs.Length; index++)
        {
            var candidate = candidates[index];
            _payloads[candidate.EnvelopeCacheKey] = accepted is null ? mutations[index].Payload! : accepted[index].Payload;
            saved[index] = Revisions.Publish(inputs[index], candidate, cacheRevision: false);
            _envelopes[candidate.EnvelopeCacheKey] = candidate;
        }
        return saved;
    }

    public async ValueTask<bool> DeleteAsync(TContract contractInstance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstance);
        if (_options.RecordSync is not null)
            throw new NotSupportedException("Use the local and remote repository to issue a synchronized deletion.");
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var envelope = contractInstance.Envelope ?? throw new InvalidOperationException("The entity has not been persisted.");
        if (envelope.State == StorageObjectState.Deleted) return false;
        var key = envelope.EnvelopeCacheKey;
        if (key == ClockKey) throw new ArgumentException("Reserved physical key.");
        var current = await RevisionForMutationAsync(key, cancellationToken).ConfigureAwait(false);
        await PrepareAsync(envelope, false, current, cancellationToken, deleting: true).ConfigureAwait(false);
        try
        {
            if (_options.RecordProjection is null)
                await _store.ApplyBatchAsync([new(key, null)], cancellationToken).ConfigureAwait(false);
            else
                await _store.ExecuteAsync(new() { Command = EncodedStoreCommand.CommitRecords,
                    Mutations = [new(key, null) { ExpectedRevision = envelope.RevisionTimestampUtcMicroseconds }] },
                    cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteCommitOutcomeUnknownException exception)
        { throw new RemoteRepositoryCommitOutcomeUnknownException(new Dictionary<string, long?> { [key] = null }, exception); }
        _payloads.Remove(key);
        _envelopes.Remove(key);
        envelope.State = StorageObjectState.Deleted;
        return true;
    }

    private async ValueTask<IObjectEnvelope<TContract>> PrepareAsync(IObjectEnvelope<TContract> candidate,
        bool inserting, long? current, CancellationToken token, bool deleting = false)
    {
        async ValueTask<TContract?> ReadCurrent(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Obtain the value only if the strategy needs it, reusing an already
            // validated envelope in this lease whenever possible.
            return (await GetPhysicalAsync(candidate.EnvelopeCacheKey, ct).ConfigureAwait(false))?.ObjectInstance;
        }
        try { return await Revisions.PrepareWithCurrentAsync(candidate, inserting, current, ReadCurrent, token, deleting).ConfigureAwait(false); }
        catch (WriteConflictException<TContract> conflict)
        {
            // Invoked by the caller after this operation releases its lease, never against its stale snapshot.
            throw new WriteConflictException<TContract>(new(conflict.Key, conflict.ExpectedRevision,
                conflict.CurrentRevision, inserting, candidate, ct => _readFresh(conflict.Key, ct)),
                conflict.Reason is null ? null : new EnvelopeWriteRejected<TContract>(conflict.Reason, conflict.Properties));
        }
    }

    public async Task<TContract> ReadAsync(FileInfo file, CancellationToken cancellationToken = default)
        => (await GetPhysicalAsync(file.Name, cancellationToken).ConfigureAwait(false))?.ObjectInstance
            ?? throw new FileNotFoundException("Remote envelope not found.");

    // This operation-scoped provider does not expose subscriptions beyond its snapshot lifetime.
    public IContractSubscription SubscribeToAdded(Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
    public IContractSubscription SubscribeToRemoved(Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
    public IContractSubscription SubscribeToStored(Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
    public IContractSubscription SubscribeToDeleted(Func<IObjectEnvelope<TContract>, ValueTask> handler, Func<ValueTask<bool>>? keepAlive = null) => new Subscription();
    public ValueTask ContractAdded(IObjectEnvelope<TContract> envelope, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask ContractRemoved(IObjectEnvelope<TContract> envelope, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask ContractStored(IObjectEnvelope<TContract> envelope, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask ContractDeleted(IObjectEnvelope<TContract> envelope, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    private sealed class Subscription : IContractSubscription
    { public bool IsDisposed { get; private set; } public void Dispose() => IsDisposed = true; }

    private sealed class SnapshotClock : IRevisionTimestampGenerator
    {
        private long _next, _last;
        internal long Floor { get; set; }
        internal void Reserve(byte[] range)
        {
            if (range.Length != 16) throw new InvalidDataException("Invalid revision reservation.");
            _next = BinaryPrimitives.ReadInt64LittleEndian(range);
            _last = BinaryPrimitives.ReadInt64LittleEndian(range.AsSpan(8));
            if (_next <= Floor || _last < _next || _last == long.MaxValue)
                throw new InvalidDataException("Invalid revision reservation.");
            Floor = _last;
        }
        public long Next(long observedRevisionTimestampUtcMicroseconds)
        {
            if (_next <= observedRevisionTimestampUtcMicroseconds || _next > _last)
                throw new InvalidDataException("The server reservation does not cover this write.");
            return _next++;
        }
    }
}
