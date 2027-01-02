// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Repositories.Notifications;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>One bounded current-state snapshot, protected by one exclusive remote session.</summary>
internal sealed partial class RemoteEnvelopeRepository<TContract> :
    ITcpOperationEnvelopes<TContract>, IEnvelopeRepositoryInitializationStream<TContract>,
    IReaderAndWriter<TContract>, IObjectReader<TContract>, IObjectWriter<TContract>, IFirstKeyReader<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private const string ClockKey = RepositoryRevisionStore.ClockKey;
    private readonly TcpRepositoryOptions<TContract> _options;
    private readonly IEncodedEnvelopeStore _store;
    private readonly EncodedEnvelopeSerializer<TContract>? _codec;
    private readonly bool _serializerConsumesContext;
    private readonly string _encryptionProvider;
    private readonly IEnvelopeLifecycle<TContract> _lifecycle;
    private readonly IEnvelopeStorageIdentityFactory<TContract> _identity;
    private readonly Dictionary<string, byte[]> _payloads;
    // For full snapshot leases without a keyed directory. Computed during
    // validation and maintained only after confirmed changes.
    private long _payloadBytes;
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
        IObjectSerializer<TContract> serializer, EncodedEnvelopeSerializer<TContract>? codec, string encryptionProvider,
        IEnvelopeLifecycle<TContract> lifecycle,
        IEnvelopeStorageIdentityFactory<TContract> identity, Func<string, CancellationToken, ValueTask<TContract?>> readFresh,
        RepositoryKeyDirectory? directory = null, string? snapshotCursor = null, bool validateIndexGetters = false,
        Snapshot? matches = null, bool sequentialRead = false)
    {
        _readFresh = readFresh; _options = options; _store = store; _lifecycle = lifecycle; _identity = identity;
        _serializerConsumesContext = serializer is IContextualObjectSerializer<TContract>;
        _encryptionProvider = encryptionProvider;
        _codec = codec;
        _serializer = serializer;
        _directory = directory;
        _snapshotCursor = snapshotCursor;
        _sequentialRead = sequentialRead;
        _validateIndexGetters = validateIndexGetters;
        _payloads = matches?.Payloads ?? new(StringComparer.Ordinal);
        if (matches is not null)
        {
            _clock.Floor = matches.Floor ?? 0;
            _matches = matches;
        }
    }

    public IReaderAndWriter<TContract> ReaderAndWriter => this;
    public IObjectReader<TContract> Reader => this;
    public IObjectWriter<TContract> Writer => this;

    private readonly Snapshot? _matches;
    private readonly bool _sequentialRead;
    private IReadOnlyList<IObjectEnvelope<TContract>[]>? _validatedPages;

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        => InitializeDirectoryAsync(false, cancellationToken);

    public async ValueTask InitializeDirectoryAsync(bool batchChanges, CancellationToken cancellationToken,
        string? existingKey = null)
    {
        if (_initialized) return;
        await LoadAsync(cancellationToken, batchChanges, existingKey, allowMetadata: batchChanges).ConfigureAwait(false);
        _canBatchMutations = batchChanges && _options.BatchMutationReads && !_writeWindow;
    }

    private bool _writeWindow;

    public async ValueTask<IReadOnlyCollection<string>?> OpenWriteWindowAsync(bool batchChanges, CancellationToken token)
    {
        // The next callback must see this callback's commit, even if the host
        // returns a commit receipt. Keep the cursor at the start of this lease.
        _writeWindow = true;
        var changed = await LoadAsync(token, batchChanges).ConfigureAwait(false);
        if (_validateIndexGetters)
            foreach (var envelope in _envelopes.Values)
                SearchIndexManager<TContract>.ValidateIndexGetters(envelope.ObjectInstance!, prepared: envelope.ObjectInstance is IEncodedSearchFields);
        return changed;
    }

    // Null means a complete snapshot. Otherwise the set also includes deletions,
    // which have no entry in the session's payload and envelope dictionaries.
    private async ValueTask<HashSet<string>?> LoadAsync(CancellationToken cancellationToken, bool batchChanges = false,
        string? existingKey = null, bool allowMetadata = false)
    {
        try
        {
            var limits = _options.Connection.Limits;
            var cursor = _snapshotCursor;
            HashSet<string>? changes = null;
            if (_directory is not null && cursor is null)
                (cursor, changes) = await _directory.RefreshAsync(_store, limits, cancellationToken, batchChanges).ConfigureAwait(false);
            if (cursor is null) _directory = null;
            if (_matches?.PendingSearchPage is { } first)
            {
                _matches.PendingSearchPage = null;
                if (_sequentialRead && _directory is null && !_serializerConsumesContext && ParallelWindow() is { } searchWindow)
                    _validatedPages = await ReadAheadAsync(searchWindow, cancellationToken, first).ConfigureAwait(false);
                else
                {
                    await _matches.ReadSearchAsync(_store, first, limits, cancellationToken).ConfigureAwait(false);
                    _clock.Floor = _matches.Floor ?? 0;
                }
            }
            else if (changes is null && _matches is null)
            {
                _directory?.Clear();
                if (_sequentialRead && _directory is null && _options.UseSnapshotReadAhead
                    && !_serializerConsumesContext && ParallelWindow() is { } window)
                    _validatedPages = await ReadAheadAsync(window, cancellationToken).ConfigureAwait(false);
                else
                    _clock.Floor = await ReadSnapshotAsync(_options, _store, _payloads, cancellationToken).ConfigureAwait(false) ?? 0;
            }
            else if (changes is not null) await ReadChangesAsync(changes, batchChanges, existingKey, cancellationToken).ConfigureAwait(false);
            if (_sequentialRead && _directory is null)
            {
                // Validate the complete selection before exposing even its first row.
                _validatedPages ??= [await DecodeRowsAsync(cancellationToken).ConfigureAwait(false)];
                _payloads.Clear();
            }
            else
            {
                // Local search hydration and multi-operation write windows need the
                // decoded entities. Only a keyed lease may defer materialization.
                bool metadataOnly = allowMetadata && _directory is not null && _codec?.MetadataReader is not null;
                if (!metadataOnly) _envelopes.EnsureCapacity(_payloads.Count);
                _payloadBytes = 0;
                foreach (var entry in _payloads)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var revision = metadataOnly ? ValidateMetadata(entry.Key, entry.Value)
                        : Validate(entry.Key).RevisionTimestampUtcMicroseconds;
                    if (_directory is null) _payloadBytes = checked(_payloadBytes + entry.Value.Length);
                    else _directory.Add(entry.Key, entry.Value.Length, revision);
                }
            }
            _directory?.Complete(cursor!, limits);
            _initialized = true;
            return changes;
        }
        catch
        {
            _directory?.Clear();
            throw;
        }
    }

    private IObjectEnvelope<TContract> Validate(string key) => ValidateRevision(Materialize(key));

    private IObjectEnvelope<TContract> ValidateRevision(IObjectEnvelope<TContract> envelope)
    {
        if (_options.RecordProjection is not null)
            _clock.Floor = Math.Max(_clock.Floor, envelope.RevisionTimestampUtcMicroseconds);
        CheckCoverage(envelope.RevisionTimestampUtcMicroseconds);
        return envelope;
    }

    private long CheckCoverage(long revision)
    {
        if (revision <= 0 || revision > _clock.Floor)
            throw new InvalidDataException("The record revision is not covered by the durable repository clock.");
        return revision;
    }

    // Shared bounds and duplicate checks for a full enumeration or a filtered
    // response. Inserting matches in wire order keeps SearchFirst and SearchMany aligned.
    internal sealed class Snapshot(TcpRepositoryOptions<TContract> options, Dictionary<string, byte[]> payloads)
    {
        private long _bytes;
        internal Dictionary<string, byte[]> Payloads => payloads;
        internal long? Floor { get; private set; }
        internal EncodedStoreResponse? PendingSearchPage { get; set; }

        internal static ValueTask<EncodedStoreResponse> ContinueSearchAsync(IEncodedEnvelopeStore store,
            string after, int size, CancellationToken token)
            => store.ExecuteAsync(new() { Command = EncodedStoreCommand.Search, AfterKey = after, PageSize = size }, token);

        internal async ValueTask ReadSearchAsync(IEncodedEnvelopeStore store, EncodedStoreResponse page,
            TransportLimits limits, CancellationToken token)
        {
            ReserveFirstPage(page.Records!.Length);
            while (true)
            {
                if (page.Payload is { } clock) Add(new(ClockKey, clock));
                foreach (var item in page.Records!)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Key == ClockKey) throw new InvalidDataException("Unexpected clock in search records.");
                    Add(item);
                }
                if (page.NextAfterKey is not { } after) return;
                page = await ContinueSearchAsync(store, after, limits.MaximumPageItems, token).ConfigureAwait(false);
            }
        }

        internal void ReserveFirstPage(int count)
        {
            if (payloads.Count == 0 && count > 0)
                payloads.EnsureCapacity(Math.Min(options.MaximumSnapshotRecords, count));
        }

        internal void Add(EncodedRecord record) => Add(record, retainPayload: true);

        internal void Add(EncodedRecord record, bool retainPayload)
        {
            _bytes = checked(_bytes + record.Payload.Length);
            if (_bytes > options.MaximumSnapshotBytes) throw SnapshotLimit("The remote snapshot exceeds its byte limit.");
            if (record.Key == ClockKey)
            {
                if (options.RecordProjection is not null) throw new InvalidDataException("Unexpected private clock in a record view.");
                if (Floor.HasValue) throw new InvalidDataException("Duplicate remote revision clock.");
                Floor = RepositoryRevisionStore.DecodeClock(record.Payload);
                return;
            }
            if (payloads.Count >= options.MaximumSnapshotRecords)
                throw SnapshotLimit("The remote snapshot exceeds its record limit.");
            if (!payloads.TryAdd(record.Key, retainPayload ? record.Payload : []))
                throw new InvalidDataException("The remote snapshot contains duplicate keys.");
        }
    }

    private static Exception SnapshotLimit(string message) => InterfaceDB.Repositories.PageMeasurement.Current is null
        ? new InvalidDataException(message) : new InterfaceDB.Repositories.QueryBudgetExceededException(message);

    internal static async ValueTask<long?> ReadSnapshotAsync(TcpRepositoryOptions<TContract> options,
        IEncodedEnvelopeStore store, Dictionary<string, byte[]> payloads, CancellationToken cancellationToken,
        EncodedStoreResponse? firstPage = null)
    {
        var snapshot = new Snapshot(options, payloads);
        string? after = null;
        do
        {
            var page = firstPage ?? await store.EnumerateAsync(options.Connection.Limits.MaximumPageItems, after, cancellationToken).ConfigureAwait(false);
            firstPage = null;
            snapshot.ReserveFirstPage(page.Records?.Length ?? 0);
            foreach (var record in page.Records ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                snapshot.Add(record);
            }
            after = NextPage(page, after);
        } while (after is not null);
        return snapshot.Floor;
    }

    private static string? NextPage(EncodedStoreResponse page, string? after)
    {
        if (page.NextAfterKey is { } next && after is not null && StringComparer.Ordinal.Compare(next, after) <= 0)
            throw new InvalidDataException("The remote enumeration cursor did not advance.");
        return page.NextAfterKey;
    }

    private IObjectEnvelope<TContract> Materialize(string key)
    {
        if (_envelopes.TryGetValue(key, out var cached)) return cached;
        var envelope = Decode(key, _payloads[key]);
        _envelopes.Add(key, envelope);
        return envelope;
    }

    private IObjectEnvelope<TContract> Decode(string key, byte[] payload)
    {
        if (InterfaceDB.Repositories.PageMeasurement.Current is { } page) Interlocked.Increment(ref page.Decoded);
        var envelope = _options.RecordProjection is { } projection ? DecodeView(projection, key, payload)
            : _codec!.Deserialize(key, payload, Context(key));
        if (envelope.VersionTag != _options.Contract.ActiveVersion)
            throw new InvalidDataException("A stored envelope baseline differs from the configured contract.");
        envelope.Location = key;
        envelope.State = StorageObjectState.Active;
        _ = _lifecycle.Unwrap(envelope);
        return envelope;
    }

    private IObjectEnvelope<TContract> DecodeView(ITcpRecordProjection<TContract> projection, string key, byte[] payload)
    {
        var reference = TcpRecordProtocol.Reference(key, payload);
        ReadOnlyMemory<byte> fields = payload.AsMemory(TcpRecordProtocol.HeaderBytes);
        var sync = _options.RecordSync;
        var receipt = sync is null ? default : RecordReceipt.Read(ref fields);
        var item = receipt.Deleted ? sync!.DecodeId(fields) : projection.DecodeView(fields);
        if (item is null || item.Envelope is not null || !_options.RuntimeTypes.Contains(item.GetType()))
            throw new InvalidDataException("A record view needs a detached, enrolled implementation.");
        StoredContractEnvelopeAccessor<TContract>.ValidateType(item);
        var envelope = new FileObjectEnvelope<TContract>(_options.Contract)
        {
            EnvelopeCacheKey = reference.RecordId, RevisionTimestampUtcMicroseconds = reference.Revision,
            VersionTag = _options.Contract.ActiveVersion!, ImplementationTypeName = item.GetType().AssemblyQualifiedName,
            ObjectInstance = item, State = StorageObjectState.Active, Location = key, ExtensionMetadata = sync?.Write(receipt)
        };
        RecordIdentityBindings<TContract>.Attach(item, reference, payload);
        return envelope;
    }

    // Field encryption has its own lifecycle context factory. Only whole-envelope
    // serializers that consume associated data need this per-record hash.
    private byte[] Context(string key) => _serializerConsumesContext
        ? StorageEncryptionContext.Create(_options.Contract, _encryptionProvider, key)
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
        await FetchVerifiedAsync(physicalStorageKey, prior, cancellationToken, metadataOnly: false).ConfigureAwait(false);
        return _envelopes[physicalStorageKey];
    }

    private IEnumerable<string> MatchingKeys(string storageKey) =>
        _directory?.Matches(storageKey, Multiple) ?? _payloads.Keys.Where(key => Matches(key, storageKey));

    async ValueTask<TContract?> IFirstKeyReader<TContract>.ReadFirstAsync(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await InitializeAsync(token).ConfigureAwait(false);
        var first = MatchingKeys(key).FirstOrDefault();
        if (first is null) return null;
        token.ThrowIfCancellationRequested();
        var envelope = await GetPhysicalAsync(first, token).ConfigureAwait(false);
        if (envelope is null || !StorageObjectCachePolicy.TryGetObjectInstance(envelope, out var entity) || entity is null)
            throw new InvalidOperationException("Envelope does not contain an object instance.");
        StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
        return entity;
    }

    public async IAsyncEnumerable<IObjectEnvelope<TContract>> GetAsync(string storageKey,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var keys = MatchingKeys(storageKey);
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
        if (_validatedPages is { } pages)
        {
            foreach (var rows in pages)
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return row;
                }
            yield break;
        }
        if (_candidates is not null)
        {
            await foreach (var envelope in ReadCandidatesAsync(cancellationToken).ConfigureAwait(false))
                yield return envelope;
            yield break;
        }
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

    private byte[]? ProofForSave(TContract item, string key, long expected)
    {
        // A detached conditional edit has already loaded the current record under this
        // authorized lease. Borrow its proof only after the strict revision check. Never
        // give a failed edit the current proof or refresh an ordinary caller's identity.
        if (expected > 0 && _lifecycle is IStagedRecordEdit<TContract> edit && edit.IsStaged(item))
        {
            if (!_envelopes.TryGetValue(key, out var committed) || committed.ObjectInstance is not { } source
                || committed.Revision != expected || committed.RecordId != key)
                throw new InvalidOperationException("The current record is missing from this authorized session.");
            item = source;
        }
        return RecordIdentityBindings<TContract>.ForWrite(item, key, expected);
    }

    public async ValueTask<IReadOnlyList<TContract>> WriteManyAsync(IEnumerable<TContract> contractInstances,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contractInstances);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        // TcpRepository owns its bounded snapshot of the caller's collection.
        // Borrow that exact array across the internal pipeline, but recheck the
        // negotiated count because the server can lower the client's bound.
        var inputs = contractInstances as TContract[]
            ?? contractInstances.Take(_options.Connection.Limits.MaximumBatchItems).ToArray();
        // One slot is reserved for the durable clock. Never split a requested batch silently.
        if (inputs.Length >= _options.Connection.Limits.MaximumBatchItems)
            throw new ArgumentException("The batch exceeds the negotiated limit including repository metadata.");
        if (inputs.Length == 0) return [];
        if (_validateIndexGetters)
            foreach (var input in inputs) SearchIndexManager<TContract>.ValidateIndexGetters(input, prepared: input is IEncodedSearchFields);
        long imported = 0;
        for (int i = 0; i < inputs.Length; i++)
        {
            var rev = EnvelopeWriteCoordinator<TContract>.ImportedRevision(inputs[i]?.Envelope);
            if (rev > imported) imported = rev;
        }
        var projection = _options.RecordProjection;
        if (projection is not null && imported > 0)
            throw new NotSupportedException("Record access does not permit remote imports.");
        byte[]? importPayload = null;
        if (imported > 0) { importPayload = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(importPayload, imported); }
        var reservation = await _store.ExecuteAsync(new() { Command = EncodedStoreCommand.ReserveRevisions,
            PageSize = inputs.Length, Payload = importPayload }, cancellationToken).ConfigureAwait(false);
        _clock.Reserve(reservation.Payload ?? throw new InvalidDataException("Missing revision reservation."));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        Queue<MutationReadWindow>? windows = null;
        if (inputs.Length > 1 && _canBatchMutations && imported == 0 && _directory is not null
            && _options.CanReusePlainKeyMetadata(_serializer))
        {
            windows = PlanMutationReads(inputs, _directory, keys, cancellationToken);
            // Reuse the capacity only. Validate the actual wrapped keys independently.
            keys.Clear();
        }
        List<IObjectEnvelope<TContract>>? candidates = null;
        EncodedMutation[]? mutations = null;
        IObjectEnvelope<TContract>?[]? unchanged = null;
        var command = projection is null ? EncodedStoreCommand.ApplyBatch : EncodedStoreCommand.CommitRecords;
        // Earlier allocations cannot be freed inside this insert/update batch. Keep the
        // next probe per exact logical key, never across leases or failed attempts.
        Dictionary<string, int>? nextSuffix = null;
        for (var index = 0; index < inputs.Length; index++)
        {
            if (windows is { Count: > 0 } && windows.Peek().Start == index)
                await ReadMutationWindowAsync(windows.Dequeue().Reads, _directory!, cancellationToken).ConfigureAwait(false);
            var input = inputs[index] ?? throw new ArgumentException("A batch entity is null.");
            if (input.Envelope?.State == StorageObjectState.Deleted)
                throw new InvalidOperationException("A deleted entity cannot be saved again.");
            var inserting = input.Envelope is null || string.IsNullOrWhiteSpace(input.Envelope.EnvelopeCacheKey);
            var staging = inserting ? _lifecycle as IStagedEnvelopeLifecycle<TContract> : null;
            var candidate = staging?.Stage(input) ?? await _lifecycle.WrapAsync(input).ConfigureAwait(false);
            if (inserting && _identity.ObjectCardinality == StorageObjectCardinality.Multiple)
            {
                var logical = candidate.EnvelopeCacheKey;
                if (inputs.Length > 1) nextSuffix ??= new(StringComparer.Ordinal);
                var suffix = nextSuffix?.GetValueOrDefault(logical) ?? 0;
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    candidate.EnvelopeCacheKey = logical + "-" + suffix.ToString(CultureInfo.InvariantCulture);
                    suffix = checked(suffix + 1);
                }
                while (Contains(candidate.EnvelopeCacheKey) || keys.Contains(candidate.EnvelopeCacheKey));
                if (nextSuffix is not null) nextSuffix[logical] = suffix;
            }
            var key = candidate.EnvelopeCacheKey;
            if (key == ClockKey || !keys.Add(key)) throw new ArgumentException("Reserved or duplicate physical key.");
            staging?.Seal(candidate);
            candidate.Location = key;
            candidate.ImplementationTypeName = input.GetType().AssemblyQualifiedName;
            candidate.State = StorageObjectState.Active;
            var current = await RevisionForMutationAsync(key, cancellationToken).ConfigureAwait(false);
            var expected = candidate.RevisionTimestampUtcMicroseconds;
            // Opaque writes already own and have verified the previous bytes in this
            // lease. A projected edit must always run its host-side policy.
            byte[]? previous = null;
            if (projection is not null || !_options.StoragePolicy.SkipUnchangedSaves || imported != 0 ||
                _options.ScopedKeys is not null || _options.Encryptor is not { IsPassthrough: true } ||
                !_payloads.TryGetValue(key, out previous) ||
                !Revisions.TryPrepareComparison(candidate, inserting, current, cancellationToken))
            {
                previous = null;
                candidate = await PrepareAsync(candidate, inserting, current, cancellationToken).ConfigureAwait(false);
            }
            var receipt = _options.RecordSync?.Read(candidate.ExtensionMetadata);
            if (receipt is { Deleted: true })
            {
                if (inputs.Length != 1) throw new NotSupportedException("Synchronize one deletion at a time.");
                command = EncodedStoreCommand.CommitTombstones;
            }
            var payload = projection is null ? _codec!.Serialize(key, candidate, Context(key))
                : receipt is { Deleted: true } ? _options.RecordSync!.EncodeId(candidate.ObjectInstance!)
                : projection.EncodeEdit(candidate.ObjectInstance!) ?? throw new InvalidDataException("An edit payload is required.");
            if (previous is not null)
            {
                candidate = Revisions.CompleteComparison(candidate, previous, ref payload, cancellationToken);
                if (EnvelopeWriteOutcome.IsNoChange(candidate))
                {
                    (unchanged ??= new IObjectEnvelope<TContract>?[inputs.Length])[index] = candidate;
                    continue;
                }
                _codec!.ValidatePayload(payload);
            }
            if (receipt is { } stamp) payload = stamp.Attach(payload);
            // Allocate nothing for an all-unchanged batch. For a full batch the
            // final wire array is populated directly, without a staging list.
            candidates ??= new(inputs.Length - index);
            mutations ??= new EncodedMutation[inputs.Length - index];
            mutations[candidates.Count] = new(key, payload)
            {
                ExpectedRevision = projection is null ? null : expected,
                IdentityProof = projection is null ? null : ProofForSave(input, key, expected)
            };
            candidates.Add(candidate);
        }
        // A reservation alone does not persist a clock. Release the lease without
        // sending a mutation, touching the journal or advancing a search cursor.
        if (mutations is null || candidates is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = new TContract[inputs.Length];
            for (int index = 0; index < existing.Length; index++)
                existing[index] = Revisions.Publish(inputs[index], unchanged![index]!, cacheRevision: false);
            return existing;
        }
        // Only a sparse batch needs compaction. The protocol takes an exact-size array.
        if (candidates.Count != mutations.Length) Array.Resize(ref mutations, candidates.Count);
        // Do not commit a state that this repository cannot read on its next operation.
        var recordCount = _directory?.Count ?? _payloads.Count;
        var existingBytes = _directory?.Bytes ?? _payloadBytes;
        var snapshotBytes = checked((projection is null ? 16L : 0L) + existingBytes);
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
        BatchCommitReceipt? confirmed = null;
        long[]? checkedRevisions = null;
        try
        {
            // Establish eligibility before dispatch. Nothing decoded speculatively
            // can publish an edit, establish success, or change the directory.
            var overlap = _options.UseBatchWritePipeline && !_writeWindow && _directory is not null
                && imported == 0 && projection is null && _options.CanReusePlainKeyMetadata(_serializer)
                && _store is IBatchInsertLease { IsPreparedInsert: true }
                && _serializer is IParallelEnvelopeDecoder { SupportsParallelReads: true }
                && _lifecycle is IParallelEnvelopeLifecycle { SupportsParallelReads: true };
            var pending = _store.ExecuteAsync(new()
            {
                Command = command, Payload = budget,
                UpdateHeadroom = _options.UseConcurrentUpdates && projection is null && inputs.Length == 1
                    ? _options.MaximumSnapshotBytes - snapshotBytes : null,
                Mutations = mutations
            }, cancellationToken);
            EncodedStoreResponse result;
            try
            {
                if (overlap && !pending.IsCompleted)
                    checkedRevisions = CheckBatchRevisions(mutations, candidates, pending: true);
            }
            finally
            {
                // Observe the commit exactly once, even if the local decoder failed.
                result = await pending.ConfigureAwait(false);
            }
            if (projection is null && imported == 0) confirmed = result.CommitCursors;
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
        // The preflight already subtracted all replaced payloads. For a projected
        // write only the accepted view lengths are known after acknowledgement.
        if (_directory is null) _payloadBytes = projection is null ? snapshotBytes - 16 : snapshotBytes;
        var saved = new TContract[inputs.Length];
        int changedIndex = 0;
        for (var index = 0; index < inputs.Length; index++)
        {
            if (unchanged?[index] is { } same)
            {
                saved[index] = Revisions.Publish(inputs[index], same, cacheRevision: false);
                continue;
            }
            var candidate = candidates[changedIndex];
            var next = accepted is null ? mutations[changedIndex].Payload! : accepted[changedIndex].Payload;
            if (_directory is null && projection is not null) _payloadBytes += next.Length;
            _payloads[candidate.EnvelopeCacheKey] = next;
            changedIndex++;
            saved[index] = Revisions.Publish(inputs[index], candidate, cacheRevision: false);
            if (projection is not null) RecordIdentityBindings<TContract>.Publish(saved[index], inputs[index]);
            _envelopes[candidate.EnvelopeCacheKey] = candidate;
        }
        if (confirmed is not null && !_writeWindow) ConfirmBatch(confirmed, mutations, candidates, checkedRevisions);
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
                    Mutations = [new(key, null)
                    {
                        ExpectedRevision = envelope.RevisionTimestampUtcMicroseconds,
                        IdentityProof = RecordIdentityBindings<TContract>.ForWrite(contractInstance, key, envelope.RevisionTimestampUtcMicroseconds)
                    }] },
                    cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteCommitOutcomeUnknownException exception)
        { throw new RemoteRepositoryCommitOutcomeUnknownException(new Dictionary<string, long?> { [key] = null }, exception); }
        if (_payloads.Remove(key, out var removed) && _directory is null) _payloadBytes -= removed.Length;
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
