// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>Shared envelope policy. Providers hold their write guard from validation through commit and cache publication.</summary>
public sealed class EnvelopeWriteCoordinator<TContract> : IRevisionFloor where TContract : class, IStoredContract<TContract>
{
    // Infrastructure writes always use strict matching, even with a custom conflict policy.
    // The sealed rule has no state. Revision clocks, guards and decisions stay per owner.
    private static readonly IWriteConflictStrategy<TContract> Strict = new StrictTimestampMatchStrategy<TContract>();
    private readonly IWriteConflictStrategy<TContract> _strategy;
    private readonly IRevisionTimestampGenerator _clock;
    private readonly CommittedRevisions _revisions = new();
    private readonly WriteGuards _guards = new();

    internal int TrackedRevisionCount => _revisions.Count;

    // The writer seeds the old revision before I/O. Reads may seed only unknown
    // entries, so a record read ahead of index publication cannot pass this check.
    internal bool IsPublishedRevision(string key, long revision)
        => _revisions.TryGet(key, out var current) && current == revision;
    private readonly IRevisionObjectSerializer<TContract> _serializer;
    private readonly IEnvelopeLifecycle<TContract> _lifecycle;
    private readonly RetainedEditingSupport<TContract>? _editing;
    private readonly Func<string, byte[]>? _contextFactory;
    private static readonly ConditionalWeakTable<IObjectEnvelope<TContract>, EnvelopeWriteCondition> Conditions = new();

    public EnvelopeWriteCoordinator(string storeRoot, IObjectSerializer<TContract> serializer,
        IEnvelopeLifecycle<TContract> lifecycle, IWriteConflictStrategy<TContract>? strategy = null)
        : this(storeRoot, serializer, lifecycle, strategy, null) { }

    public EnvelopeWriteCoordinator(string storeRoot, IObjectSerializer<TContract> serializer,
        IEnvelopeLifecycle<TContract> lifecycle, IWriteConflictStrategy<TContract>? strategy,
        RetainedEditingSupport<TContract>? editing,
        Func<string, byte[]>? contextFactory = null)
        : this(new StoreRevisionClock(storeRoot), serializer, lifecycle, strategy, editing, contextFactory) { }

    /// <summary>
    /// Providers supplying a clock must reserve revisions durably under their authoritative
    /// write guard before publishing an accepted commit. The clock must survive deletion/reopen.
    /// </summary>
    public EnvelopeWriteCoordinator(IRevisionTimestampGenerator clock, IObjectSerializer<TContract> serializer,
        IEnvelopeLifecycle<TContract> lifecycle, IWriteConflictStrategy<TContract>? strategy = null,
        RetainedEditingSupport<TContract>? editing = null, Func<string, byte[]>? contextFactory = null)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _serializer = serializer as IRevisionObjectSerializer<TContract>
            ?? throw new NotSupportedException("Envelope writes require an IRevisionObjectSerializer that preserves revision timestamps.");
        _lifecycle = lifecycle;
        _strategy = strategy ?? Strict;
        _editing = editing;
        _contextFactory = contextFactory;
    }

    long IRevisionFloor.ReadRevisionFloor() => ReadRevisionFloor();
    internal long ReadRevisionFloor() => _clock is IRevisionFloor floor ? floor.ReadRevisionFloor()
        : throw new NotSupportedException("The writer does not expose a persistent revision floor.");

    internal static void SetCondition(IObjectEnvelope<TContract> envelope, EnvelopeWriteCondition condition)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(condition.ExpectedRevision);
        if (condition.Action == EnvelopeRevisionAction.Import && condition.SourceRevision <= 0)
            throw new ArgumentOutOfRangeException(nameof(condition), "Imports require a positive source revision.");
        Conditions.Remove(envelope);
        Conditions.Add(envelope, condition with { ExpectedExtensionMetadata = condition.ExpectedExtensionMetadata?.ToArray() });
        envelope.RevisionTimestampUtcMicroseconds = condition.ExpectedRevision;
    }

    /// <summary>Returns the explicit import revision staged for this write, or zero for an ordinary save.</summary>
    public static long ImportedRevision(IObjectEnvelope<TContract>? envelope)
        => envelope is not null && Conditions.TryGetValue(envelope, out var condition)
            && condition.Action == EnvelopeRevisionAction.Import ? condition.SourceRevision : 0;

    internal static void CopyCondition(IObjectEnvelope<TContract> source, IObjectEnvelope<TContract> target)
    {
        if (Conditions.TryGetValue(source, out var condition)) SetCondition(target, condition);
    }

    internal static bool ExpectsMissing(IObjectEnvelope<TContract> envelope)
        => Conditions.TryGetValue(envelope, out var condition) && condition.ExpectedMissing;

    internal static bool IsMetadataOnly(IObjectEnvelope<TContract> envelope)
        => Conditions.TryGetValue(envelope, out var condition) && condition.Action == EnvelopeRevisionAction.MetadataOnly;

    internal static bool IsQuietImport(IObjectEnvelope<TContract> envelope)
        => Conditions.TryGetValue(envelope, out var condition) && condition.QuietImport;

    public ValueTask<IDisposable> AcquireAsync(string key, CancellationToken token)
    {
        EnvelopeResolverScope.ThrowIfActive();
        return _guards.AcquireAsync(key, token);
    }

    public ValueTask<IDisposable> AcquireAsync(IEnumerable<string> keys, CancellationToken token)
    {
        EnvelopeResolverScope.ThrowIfActive();
        return _guards.AcquireAsync(keys, token);
    }

    public ValueTask<IDisposable> AcquireMaintenanceAsync(CancellationToken token)
    {
        EnvelopeResolverScope.ThrowIfActive();
        return _guards.AcquireMaintenanceAsync(token);
    }

    public async ValueTask<long?> ReadCommittedRevisionAsync(string key, Func<CancellationToken, ValueTask<byte[]?>> read, CancellationToken token)
    {
        if (_revisions.TryGet(key, out var revision)) return revision;
        var payload = await read(token).ConfigureAwait(false);
        var current = payload is null ? (long?)null : ReadStoredRevision(key, payload);
        Committed(key, current);
        return current;
    }

    public void Committed(string key, long? revision) => _revisions.Committed(key, revision);

    public void ObserveCommittedPayload(string key, ReadOnlyMemory<byte> payload)
        => ObserveCommittedRevision(key, ReadStoredRevision(key, payload));

    public void ObserveCommittedRevision(string key, long revision) => _revisions.ObserveCommittedRevision(key, revision);

    internal bool CanCompare(IObjectEnvelope<TContract> candidate) => CanCompare(candidate, out _);

    private bool CanCompare(IObjectEnvelope<TContract> candidate, out EnvelopeWriteCondition? condition)
    {
        condition = null;
        return
            _editing is null && _strategy.ComparesRevisionsOnly &&
            _serializer is IDeferredEnvelopeRevision writer &&
            _serializer is not (IContextualObjectSerializer<TContract> or IRotationAwareObjectSerializer<TContract>) &&
            _lifecycle is IPlainEnvelopeLifecycle { SupportsRevisionComparison: true } &&
            (candidate is IEncryptedFieldPresence { HasEncryptedFieldValues: false } ||
                candidate.EncryptedFields is IStorageStringFrames { Count: 0 } && writer is IStorageFieldTableSerializer { SupportsStorageFieldTable: true }) &&
            candidate is not IRuntimeEdit<TContract> &&
            (!Conditions.TryGetValue(candidate, out condition) ||
                condition is { Action: EnvelopeRevisionAction.Advance, ExpectedMissing: false, ExtensionMetadataOnChange: not null }
                && writer is IDeferredEnvelopeMetadata) &&
            candidate.ObjectInstance is { } instance && writer.CanDeferRevision(instance.GetType());
    }

    // Call only under the provider's authoritative write guard. A stale candidate
    // takes the normal conflict path even if every proposed value would match.
    internal bool TryPrepareComparison(IObjectEnvelope<TContract> candidate, bool inserting, long? current,
        CancellationToken token)
    {
        if (inserting || current is not > 0 || !CanCompare(candidate, out var condition) ||
            !RevisionRules.Matches(false, current, candidate.RevisionTimestampUtcMicroseconds, token))
            return false;
        CommittedRevisions.RequireStored(current.Value);
        var key = candidate.EnvelopeCacheKey;
        var location = candidate.Location;
        if (_lifecycle is IEnvelopeFieldBinding<TContract> fields) fields.BindFields(candidate);
        CheckIdentity(candidate, key, location);
        // Compare at the previous revision AND receipt. Nothing is skipped
        // unless every byte, including the active receipt, matches storage.
        if (condition is not null)
            candidate.ExtensionMetadata = condition.ExpectedExtensionMetadata;
        return true;
    }

    // Compare exactly once, at the previous revision, including schema, physical key,
    // runtime type and metadata. Only a changed item consumes a revision locally.
    internal IObjectEnvelope<TContract> CompleteComparison(IObjectEnvelope<TContract> candidate,
        ReadOnlySpan<byte> previous, ref byte[] owned, CancellationToken token)
        => CompleteComparison(candidate, previous.SequenceEqual(owned), ref owned, token);

    internal IObjectEnvelope<TContract> CompleteComparison(IObjectEnvelope<TContract> candidate,
        bool unchanged, ref byte[] owned, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (unchanged) return new RuntimeEditEnvelope<TContract>(candidate, noChange: true);
        long expected = candidate.RevisionTimestampUtcMicroseconds;
        long next = _clock.Next(expected);
        if (Conditions.TryGetValue(candidate, out var condition) && condition.ExtensionMetadataOnChange is { } metadata)
        {
            owned = ((IDeferredEnvelopeMetadata)_serializer).WriteRevisionAndMetadata(owned, expected, next, metadata);
            candidate.ExtensionMetadata = metadata;
        }
        else
            owned = ((IDeferredEnvelopeRevision)_serializer).WriteRevision(owned, expected, next);
        candidate.RevisionTimestampUtcMicroseconds = next;
        return candidate;
    }

    public ValueTask<IObjectEnvelope<TContract>> PrepareAsync(IObjectEnvelope<TContract> candidate, bool isInsert,
        long? current, Func<CancellationToken, ValueTask<byte[]?>> read, CancellationToken token, bool deleting = false)
    {
        var key = candidate.EnvelopeCacheKey;
        var location = candidate.Location;
        async ValueTask<TContract?> ReadCurrent(CancellationToken ct)
        {
            var bytes = await read(ct).ConfigureAwait(false);
            if (bytes is null) return null;
            var envelope = DeserializeStored(key, bytes);
            envelope.EnvelopeCacheKey = key; envelope.Location = location;
            return _lifecycle.Unwrap(envelope);
        }
        return PrepareWithCurrentAsync(candidate, isInsert, current, ReadCurrent, token, deleting);
    }

    /// <summary>
    /// Uses a provider's already materialized current record instead of decoding its payload again.
    /// The provider must hold its authoritative write guard and supply key-validated committed state
    /// matching <paramref name="current"/>. Custom conflict strategies may edit returned objects;
    /// providers using those strategies must supply isolated copies.
    /// </summary>
    public ValueTask<IObjectEnvelope<TContract>> PrepareWithCurrentAsync(
        IObjectEnvelope<TContract> candidate, bool isInsert, long? current,
        Func<CancellationToken, ValueTask<TContract?>> readCurrent, CancellationToken token, bool deleting = false)
        => PrepareCoreAsync(candidate, isInsert, current, readCurrent, null, token, deleting);

    // A provider with a keyed reader can reuse the delegate for the lifetime of the
    // repository. Only bind a specific key if this write actually needs a context.
    internal ValueTask<IObjectEnvelope<TContract>> PrepareWithLookupAsync(
        IObjectEnvelope<TContract> candidate, bool isInsert, long? current,
        Func<string, CancellationToken, ValueTask<TContract?>> lookup, CancellationToken token, bool deleting = false)
        => PrepareCoreAsync(candidate, isInsert, current, null, lookup, token, deleting);

    private static Func<CancellationToken, ValueTask<TContract?>> BindLookup(
        Func<string, CancellationToken, ValueTask<TContract?>> lookup, string key)
        => token => lookup(key, token);

    private async ValueTask<IObjectEnvelope<TContract>> PrepareCoreAsync(
        IObjectEnvelope<TContract> candidate, bool isInsert, long? current,
        Func<CancellationToken, ValueTask<TContract?>>? readCurrent,
        Func<string, CancellationToken, ValueTask<TContract?>>? lookup, CancellationToken token, bool deleting)
    {
        if (lookup is null) ArgumentNullException.ThrowIfNull(readCurrent);
        if (current.HasValue) CommittedRevisions.RequireStored(current.Value);
        var key = candidate.EnvelopeCacheKey;
        var location = candidate.Location;
        var expected = candidate.RevisionTimestampUtcMicroseconds;
        Conditions.TryGetValue(candidate, out var condition);
        // Providers have finalized physical identity. A strategy may materialize the candidate
        // immediately, so authenticate fields at that identity before exposing it to the strategy.
        if (!deleting && _lifecycle is InterfaceDB.Security.Encryption.IEnvelopeFieldBinding<TContract> incomingFields)
            incomingFields.BindFields(candidate);
        // The sealed strict policy only compares revisions. Keep the full context for
        // rejections (including their lazy current reader), resolvers, edits and imports.
        if (lookup is not null && condition is null && _strategy.ComparesRevisionsOnly
            && candidate is not IRuntimeEdit<TContract>)
        {
            if (RevisionRules.Matches(isInsert, current, expected, token))
            {
                CheckIdentity(candidate, key, location);
                if (!deleting) StampRevision(candidate, condition, current, expected);
                return candidate;
            }
        }
        readCurrent ??= BindLookup(lookup!, key);
        var context = new EnvelopeWriteConflict<TContract>(key, expected, current, isInsert || condition?.ExpectedMissing == true, candidate, readCurrent);
        var decision = condition is null && (!_strategy.ComparesRevisionsOnly || candidate is IRuntimeEdit<TContract>)
            ? await DecideExtendedAsync(context, deleting, token).ConfigureAwait(false)
            : await (condition is null ? _strategy : Strict).DecideAsync(context, token).ConfigureAwait(false);
        if (!decision.Accepted || decision.Disposition == EnvelopeWriteDisposition.Reject)
            throw new WriteConflictException<TContract>(context, decision);
        if (decision.Disposition == EnvelopeWriteDisposition.NoChange)
        {
            if (deleting || isInsert || current is null) throw new WriteConflictException<TContract>(context);
            var unchanged = await readCurrent(token).ConfigureAwait(false)
                ?? throw new WriteConflictException<TContract>(context);
            return new RuntimeEditEnvelope<TContract>(unchanged.Envelope!, noChange: true);
        }
        var resolved = decision.ResolvedCandidate ?? candidate;
        // Metadata-only acknowledgement needs both the revision and the delivery-state precondition.
        if (condition?.Action == EnvelopeRevisionAction.MetadataOnly)
        {
            if (current is null || deleting || isInsert) throw new InvalidOperationException("Metadata-only writes require an existing entity.");
            var existing = await readCurrent(token).ConfigureAwait(false);
            if (!(existing?.Envelope?.ExtensionMetadata ?? []).AsSpan().SequenceEqual(condition.ExpectedExtensionMetadata ?? []))
                throw new WriteConflictException<TContract>(context);
            // A materialized provider may lend its committed envelope. Stage metadata separately
            // so a failed write cannot alter the committed snapshot.
            resolved = CopyEnvelope(existing!.Envelope!);
            resolved.ObjectInstance = existing.Envelope!.ObjectInstance;
            resolved.ExtensionMetadata = candidate.ExtensionMetadata?.ToArray();
        }
        CheckIdentity(resolved, key, location);
        if (!deleting && !ReferenceEquals(resolved, candidate))
        {
            // Resolver and acknowledgement objects may belong to a caller; restage before stamping or serializing.
            var staged = CopyEnvelope(resolved);
            staged.ObjectInstance = InterfaceDB.Security.Encryption.EncryptedStorageFieldProcessor<TContract>.CloneForStorage(
                resolved.ObjectInstance ?? throw new InvalidOperationException("A resolved envelope requires an object."));
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(staged.ObjectInstance, staged);
            // A resolver can replace even a plain indexed string. Validate its
            // final projection before serialization or durable publication.
            InterfaceDB.Engine.Indexes.SearchWriteCapture<TContract>.Resolved(staged.ObjectInstance, key);
            resolved = await _lifecycle.WrapAsync(staged.ObjectInstance).ConfigureAwait(false);
            resolved.EnvelopeCacheKey = key;
            resolved.Location = location;
        }
        if (resolved is IRuntimeEdit<TContract> { Binding: not null })
        {
            var plain = CopyEnvelope(resolved, preserveEdit: false);
            plain.ObjectInstance = resolved.ObjectInstance;
            resolved = plain;
        }
        if (!deleting && !ReferenceEquals(resolved, candidate)
            && _lifecycle is InterfaceDB.Security.Encryption.IEnvelopeFieldBinding<TContract> fields)
            fields.BindFields(resolved);
        if (!deleting) StampRevision(resolved, condition, current, expected);
        if (decision is ContextDecision captured)
        {
            if (captured.PreserveMetadata) resolved.ExtensionMetadata = captured.CurrentMetadata;
            if (captured.Before is not null) CommittedWriteCapture<TContract>.RememberBefore(resolved, captured.Before);
        }
        return resolved;
    }

    private void StampRevision(IObjectEnvelope<TContract> resolved, EnvelopeWriteCondition? condition, long? current, long expected)
        => resolved.RevisionTimestampUtcMicroseconds = condition?.Action switch
        {
            EnvelopeRevisionAction.Import => ObserveImportedRevision(condition.SourceRevision),
            EnvelopeRevisionAction.MetadataOnly => current!.Value,
            _ => _clock.Next(Math.Max(current ?? 0, expected))
        };

    private static void CheckIdentity(IObjectEnvelope<TContract> resolved, string key, string? location)
    {
        if (resolved.EnvelopeCacheKey != key || resolved.Location != location)
            throw new InvalidOperationException("A write strategy cannot change physical storage identity.");
    }

    private long ReadStoredRevision(string key, ReadOnlyMemory<byte> payload)
        => _contextFactory is null
            ? _serializer.ReadRevision(payload)
            : ContextualObjectSerialization.ReadRevision(
                (IObjectSerializer<TContract>)_serializer,
                payload,
                _contextFactory(key));

    private IObjectEnvelope<TContract> DeserializeStored(string key, byte[] payload)
        => _contextFactory is null
            ? _serializer.Deserialize(payload)
            : ContextualObjectSerialization.Deserialize(
                (IObjectSerializer<TContract>)_serializer,
                payload,
                _contextFactory(key));

    // A conflict snapshot belongs to the same physical record as the proposed
    // write. Context-only serializers must never be sent through unbound overloads.
    private byte[] SerializeSnapshot(IObjectEnvelope<TContract> envelope, string key, out byte[]? associatedData)
    {
        associatedData = _contextFactory?.Invoke(key);
        return associatedData is null ? _serializer.Serialize(envelope)
            : ContextualObjectSerialization.Serialize(_serializer, envelope, associatedData);
    }

    private long ObserveImportedRevision(long revision)
    {
        _ = _clock.Next(revision); // Reserve beyond imported revisions too, before they can commit.
        return revision;
    }

    public TContract Publish(TContract input, IObjectEnvelope<TContract> committed) =>
        Publish(input, committed, cacheRevision: true);

    // Providers that always pass their authoritative in-memory revision to PrepareWithCurrentAsync
    // can avoid keeping a second map of the same keys. Persistent readers still populate theirs.
    internal TContract Publish(TContract input, IObjectEnvelope<TContract> committed, bool cacheRevision)
    {
        if (EnvelopeWriteOutcome.IsNoChange(committed)) return _lifecycle.Unwrap(committed);
        EnvelopeCommitOrder.Stamp(committed);
        var saved = _lifecycle.Unwrap(committed);
        // The caller learns its accepted token only after commit; cached committed results use their own envelope.
        if (!ReferenceEquals(saved, input))
        {
            var callerEnvelope = CopyEnvelope(committed, preserveEdit: false);
            callerEnvelope.ObjectInstance = input;
            EnvelopeCommitOrder.Copy(committed, callerEnvelope);
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(input, callerEnvelope);
        }
        Conditions.Remove(committed);
        if (cacheRevision) Committed(committed.EnvelopeCacheKey, committed.RevisionTimestampUtcMicroseconds);
        return saved;
    }

    internal static IObjectEnvelope<TContract> CopyEnvelope(IObjectEnvelope<TContract> source, bool preserveEdit = true)
    {
        IObjectEnvelope<TContract> copy = new FileObjectEnvelope<TContract>
        {
            EnvelopeCacheKey = source.EnvelopeCacheKey, VersionTag = source.VersionTag,
            RevisionTimestampUtcMicroseconds = source.RevisionTimestampUtcMicroseconds,
            Location = source.Location, State = source.State, ImplementationTypeName = source.ImplementationTypeName,
            CacheObjectInstance = source.CacheObjectInstance, ExtensionMetadata = source.ExtensionMetadata?.ToArray()
        };
        // Built-in envelopes defer their dictionary until needed. Reading an empty one
        // would allocate both the source dictionary and a redundant copy.
        if (source is not IEncryptedFieldPresence { HasEncryptedFieldValues: false })
            copy.EncryptedFields = StorageFieldMap.Copy(source.EncryptedFields);
        return preserveEdit && source is IRuntimeEdit<TContract> { Binding: { } binding }
            ? new RuntimeEditEnvelope<TContract>(copy, binding) : copy;
    }

    private async ValueTask<EnvelopeWriteDecision<TContract>> DecideExtendedAsync(
        EnvelopeWriteConflict<TContract> context, bool deleting, CancellationToken token)
    {
        var binding = (context.Candidate as IRuntimeEdit<TContract>)?.Binding;
        if (binding is not null && (!ReferenceEquals(binding.Owner, _editing)
            || !ReferenceEquals(binding.Reference.Owner, _editing) || binding.Reference.Key != context.Key
            || binding.Reference.Revision != context.ExpectedRevision || binding.Use is null))
            return new EnvelopeWriteRejected<TContract>("Invalid retained editing reference or submission. Use the issuing session's SaveAsync.");
        if (binding is not null && (!binding.Use!.IsSameIncarnation || context.CurrentRevision is null))
            return new EnvelopeWriteRejected<TContract>("The original entity incarnation was deleted.");
        var extended = new ExtendedConflict(this, context, binding, deleting);
        using var resolverScope = new EnvelopeResolverScope();
        var decision = await _strategy.DecideAsync(extended, token).ConfigureAwait(false);
        var captureBefore = decision.ResolvedCandidate is not null && CommittedWriteCapture<TContract>.Enabled;
        if (decision.Accepted && decision.Disposition == EnvelopeWriteDisposition.Commit
            && context.CurrentRevision is not null && (binding is not null || captureBefore))
        {
            var current = await context.ReadCurrentAsync(token).ConfigureAwait(false)
                ?? throw new RetainedVersionUnavailableException("The current entity is missing.");
            if (binding is not null && (current.Envelope!.VersionTag != binding.VersionTag
                || current.Envelope.ImplementationTypeName != binding.ImplementationTypeName))
                return new EnvelopeWriteRejected<TContract>("The retained contract version or concrete type is incompatible with current state.");
            ICommittedEnvelopeSnapshot<TContract>? before = null;
            if (captureBefore)
            {
                var staged = await _lifecycle.WrapAsync(current).ConfigureAwait(false);
                var snapshot = SerializeSnapshot(staged, context.Key, out var associatedData);
                before = new CommittedEnvelopeSnapshot<TContract>(snapshot,
                    _serializer, _lifecycle, context.Key, context.Candidate.Location, associatedData);
            }
            return new ContextDecision(decision, before, binding is not null, current.Envelope!.ExtensionMetadata?.ToArray());
        }
        return decision;
    }

    private sealed record ContextDecision(EnvelopeWriteDecision<TContract> Inner, ICommittedEnvelopeSnapshot<TContract>? Before,
        bool PreserveMetadata, byte[]? CurrentMetadata)
        : EnvelopeWriteDecision<TContract>(Inner.Accepted, Inner.ResolvedCandidate);

    private sealed record ExtendedConflict : EnvelopeWriteConflict<TContract>
    {
        private readonly EnvelopeWriteCoordinator<TContract> _owner;
        private readonly EditBinding<TContract>? _binding;
        public override bool IsDelete { get; }
        public override RetainedVersionReference? OriginalVersion => _binding?.Reference;
        internal ExtendedConflict(EnvelopeWriteCoordinator<TContract> owner, EnvelopeWriteConflict<TContract> context,
            EditBinding<TContract>? binding, bool deleting)
            : base(context.Key, context.ExpectedRevision, context.CurrentRevision, context.IsInsert, context.Candidate, context.ReadCurrentAsync)
        { _owner = owner; _binding = binding; IsDelete = deleting; }
        public override async ValueTask<TContract> ReadOriginalAsync(CancellationToken token = default)
        {
            if (_binding?.Use is null) throw new RetainedVersionUnavailableException("Original committed version was not retained before editing.");
            var value = _binding.Owner.Materialize(await _binding.Use.ReadAsync(token).ConfigureAwait(false), Key, _binding.Location);
            if (value.Envelope!.RevisionTimestampUtcMicroseconds != ExpectedRevision)
                throw new RetainedVersionUnavailableException("The retained record has a different original revision.");
            return value;
        }
        public override ValueTask<TContract> ReadIncomingAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var payload = _owner.SerializeSnapshot(Candidate, Key, out var associatedData);
            var envelope = ContextualObjectSerialization.DeserializeSnapshot(_owner._serializer, payload, associatedData, Key);
            envelope.Location = Candidate.Location; envelope.EnvelopeCacheKey = Key;
            return ValueTask.FromResult(_owner._lifecycle.Unwrap(envelope));
        }
        public override async ValueTask<IObjectEnvelope<TContract>> PrepareResolvedAsync(TContract resolved, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var current = await ReadCurrentAsync(token).ConfigureAwait(false)
                ?? throw new RetainedVersionUnavailableException("The current entity was deleted.");
            // Keep logical values until the common replacement-candidate path prepares
            // storage. Encrypting here would scrub the backing fields before that second
            // preparation, making an encrypted value indistinguishable from an explicit null.
            var envelope = CopyEnvelope(resolved.Envelope ?? current.Envelope!);
            envelope.ObjectInstance = InterfaceDB.Security.Encryption.EncryptedStorageFieldProcessor<TContract>.CloneForStorage(resolved);
            StoredContractEnvelopeAccessor<TContract>.SetEnvelope(envelope.ObjectInstance, envelope);
            envelope.EnvelopeCacheKey = Key; envelope.Location = Candidate.Location;
            envelope.ExtensionMetadata = current.Envelope!.ExtensionMetadata?.ToArray();
            envelope.VersionTag = current.Envelope.VersionTag;
            return envelope;
        }
    }
}
