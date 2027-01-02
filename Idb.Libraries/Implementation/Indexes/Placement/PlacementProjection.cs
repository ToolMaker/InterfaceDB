// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

// Validate and compile once. An arbitrary selector could call a method or capture a second row,
// losing the connection between a derived field and the source's property access policy.
internal sealed class PlacementProjection<TSource, TEntry>
    where TSource : class, IStoredContract<TSource>
    where TEntry : class, IStoredContract<TEntry>, IPlacedIndexEntry
{
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly Func<TSource, TEntry> _project;
    private readonly Func<TEntry, TEntry, bool> _equal;
    private readonly Func<TEntry, TSource, bool> _matchesSource;
    private readonly bool _requiresDecodedValues;

    internal PlacementProjection(Expression<Func<TSource, TEntry>> projection)
    {
        if (projection.Body is not MemberInitExpression { NewExpression.Arguments.Count: 0 } init
            || init.Bindings.Count == 0)
            throw new ArgumentException("Construct an index entry using direct property assignments.", nameof(projection));
        foreach (var type in new[] { typeof(TSource), typeof(TEntry), init.Type }.SelectMany(t => t.GetInterfaces().Append(t)))
            if (type.IsDefined(typeof(StorageAccessAttribute)) || type.IsDefined(typeof(EncryptedStorageAttribute))
                || type.GetProperties().Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute))))
                throw new NotSupportedException("A placed index requires a dedicated, unscoped, unencrypted contract.");

        var fields = SearchIndexDiscovery.Discover(typeof(TEntry)).ToDictionary(d => d.Path, StringComparer.Ordinal);
        if (!fields.Remove(nameof(IPlacedIndexEntry.SourceRecordId), out var key) || !key.Mode.HasFlag(SearchIndexMode.Exact))
            throw new ArgumentException("SourceRecordId needs an exact index.");
        var left = Expression.Parameter(typeof(TEntry));
        var right = Expression.Parameter(typeof(TEntry));
        Expression equal = Expression.Constant(true);
        Expression matchesSource = Expression.Constant(true);
        foreach (var binding in init.Bindings)
        {
            var name = binding.Member.Name;
            if (binding is not MemberAssignment { Expression: MemberExpression { Member: PropertyInfo property } read }
                || read.Expression != projection.Parameters[0] || property.IsDefined(typeof(EncryptedStorageFieldAttribute))
                || !fields.Remove(name, out var field) || field.Accessors.Count != 1
                || field.Accessors[0] is not PropertyInfo target || target.PropertyType != property.PropertyType
                || !IsValue(property.PropertyType) || !_paths.TryAdd(name, property.Name))
                throw new ArgumentException($"'{name}' must directly map an unencrypted source property to an indexed value.");
            _requiresDecodedValues |= property.IsDefined(typeof(CompressedStorageFieldAttribute), true)
                || target.IsDefined(typeof(CompressedStorageFieldAttribute), true)
                || target.IsDefined(typeof(EncryptedStorageFieldAttribute), true);
            var compare = typeof(PlacementProjection<TSource, TEntry>).GetMethod(nameof(Same), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(property.PropertyType);
            equal = Expression.AndAlso(equal, Expression.Call(compare, Expression.Property(left, target), Expression.Property(right, target)));
            matchesSource = Expression.AndAlso(matchesSource, Expression.Call(compare, Expression.Property(left, target), read));
        }
        if (fields.Count > 0) throw new ArgumentException("Every user-defined entry index must have a direct source mapping.");
        _equal = Expression.Lambda<Func<TEntry, TEntry, bool>>(equal, left, right).Compile();
        _matchesSource = Expression.Lambda<Func<TEntry, TSource, bool>>(matchesSource, left, projection.Parameters[0]).Compile();
        _project = projection.Compile();
    }

    private static bool IsValue(Type type)
    {
        var value = Nullable.GetUnderlyingType(type) ?? type;
        return value.IsPrimitive || value.IsEnum || value == typeof(string) || value == typeof(decimal)
            || value == typeof(Guid) || value == typeof(DateTime) || value == typeof(DateTimeOffset)
            || value == typeof(DateOnly) || value == typeof(TimeOnly) || value == typeof(TimeSpan)
            || value == typeof(float[]);
    }

    private static bool Same<T>(T x, T y)
        => x is float[] a && y is float[] b ? a.AsSpan().SequenceEqual(b) : EqualityComparer<T>.Default.Equals(x, y);

    internal void Require(ISearchContext<TSource> context, IPlacementWorker? parent,
        string target, QueryAccessOperation operation)
    {
        if (!_paths.TryGetValue(target, out var source)) throw new UnauthorizedAccessException();
        var services = context.SearchServices;
        if (services.Access is { } policy)
            QueryAccess<TSource>.Require(policy, new(typeof(TSource), typeof(TSource), source, operation, services.Store));
        parent?.Require(source, operation);
    }

    internal void Authorize(ISearchContext<TSource> context, IPlacementWorker? parent, Expression<Func<TEntry, bool>>? predicate = null,
        MultiIndexQuery<TEntry>? query = null)
    {
        context.ValidateRead();
        if (context.SearchServices.Access is null && parent is null) return;
        if ((predicate ?? query?.Filter) is { } filter)
            foreach (var path in IndexedFilter<TEntry, TEntry>.ReferencedPaths(filter))
                Require(path, QueryAccessOperation.Filter);
        if (query is not null)
            foreach (var clause in query.Clauses)
                Require(clause.Property, clause.Mode switch
                {
                    SearchIndexMode.Exact => QueryAccessOperation.Exact,
                    SearchIndexMode.FullText => QueryAccessOperation.FullText,
                    SearchIndexMode.Vector => QueryAccessOperation.Vector,
                    _ => throw new UnauthorizedAccessException()
                });

        void Require(string target, QueryAccessOperation operation)
            => this.Require(context, parent, target, operation);
    }

    internal void ValidateTransactional()
    {
        // An encoded field can already have been cleared on the object supplied by a writer.
        if (_requiresDecodedValues)
            throw new NotSupportedException("Transactional index projections require values available during the write. Use a synchronized placement for encoded fields.");
    }

    internal TEntry Create(TSource source, string owner)
    {
        var envelope = source.Envelope ?? throw new InvalidDataException("Missing source identity.");
        return Create(source, owner, envelope.EnvelopeCacheKey, envelope.RevisionTimestampUtcMicroseconds);
    }

    internal TEntry Create(TSource source, string owner, string key, long revision)
    {
        var entry = _project(source);
        entry.SourceRecordId = key;
        entry.SourceRevision = revision;
        entry.IndexOwner = owner;
        return entry;
    }

    // Compare against the already fetched source row without constructing a new entry.
    internal bool MatchesSource(TEntry entry, TSource source) => _matchesSource(entry, source);

    internal bool Matches(TEntry a, TEntry b) => a.SourceRevision == b.SourceRevision &&
        a.IndexOwner == b.IndexOwner && a.SourceRecordId == b.SourceRecordId && _equal(a, b);
}
