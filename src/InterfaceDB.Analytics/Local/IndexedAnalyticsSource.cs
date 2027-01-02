// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Analytics;

// Bind through the actual repository selected by DI. Looking up an index manager
// by name here could bypass a wrapper's visibility or synchronization rules.
internal sealed class IndexedAnalyticsSource<T>(IRepository<T> repository) : IAnalyticsIndexSource<T>
    where T : class, IStoredContract<T>
{
    public async ValueTask<IAnalyticsReader> OpenAsync(IReadOnlyList<string> fields,
        IReadOnlyList<AnalyticsFilter> filters, bool trackChanges, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (repository is not IRelationshipParticipant<T> participant || repository is not ISearchContext<T> context ||
            context.SearchServices.Store is not string key)
            throw new NotSupportedException("Local analytics requires a registered repository with its own committed indexes.");

        // This source describes one complete local data set. A partial grant
        // requires a separate, scope-aware source including its own counts.
        foreach (var type in typeof(T).GetInterfaces().Append(typeof(T)))
            if (type.IsDefined(typeof(StorageAccessAttribute)) || type.IsDefined(typeof(EncryptedStorageAttribute)) ||
                type.GetProperties().Any(p => p.IsDefined(typeof(StorageAccessClaimAttribute))))
                throw new NotSupportedException("This contract requires a scoped analytical source.");

        var paths = fields.ToArray();
        ValidateAccess(context, paths);
        var endpoint = participant.Bind(key);
        if (endpoint.Publication is null || endpoint.File is not null)
            throw new NotSupportedException("The selected repository cannot verify a committed local index view.");
        var columns = BindColumns(paths);
        var exact = new List<(int Slot, object Value)>();
        foreach (var filter in filters)
        {
            int index = Array.IndexOf(paths, filter.Field);
            if (index < 0) throw new ArgumentException("A filter field must be included in the projection.", nameof(filters));
            if (filter is { Comparison: AnalyticsComparison.Equal, Value: { } value })
                exact.Add((columns[index].Slot, value));
        }

        await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAccess(context, paths);
        endpoint.Publication.EnsureReadable();
        var store = endpoint.Indexes ?? throw new InvalidOperationException("The committed index is unavailable.");
        return new Reader(context, paths, columns, exact.ToArray(), endpoint, store,
            trackChanges && columns.Length != 0 ? endpoint.Publication.Follow() : null);
    }

    private static void ValidateAccess(ISearchContext<T> context, string[] paths)
    {
        var services = context.SearchServices;
        if (services.Access is not { } policy) return;
        if (paths.Length == 0) context.ValidateRead();
        QueryAccess<T>.CheckPaths(policy, services.Store, typeof(T), paths);
        // A hidden field might permit a filter, but its value must never
        // become a group label or contribute to a measure without read access.
        foreach (var path in paths) context.ValidateReadPath(path);
    }

    private readonly record struct Column(int Slot, Type? EnumType);

    private static Column[] BindColumns(string[] fields)
    {
        var definitions = SearchIndexDiscovery.Discover(typeof(T));
        var columns = new Column[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var type = AnalyticsModel<T>.FieldType(fields[i]);
            int slot = 0;
            while (slot < definitions.Count && definitions[slot].Path != fields[i]) slot++;
            if (slot == definitions.Count || definitions[slot].Protected)
                throw new NotSupportedException($"Field '{fields[i]}' needs an unprotected scalar index.");
            columns[i] = new(slot, type.IsEnum ? type : null);
        }
        return columns;
    }

    private sealed class Reader(ISearchContext<T> context, string[] fields, Column[] columns,
        (int Slot, object Value)[] exact, RelationshipEndpoint<T> endpoint, ITypedSearchIndex<T> store,
        RelationshipPublication<T>.Changes? changes) : IAnalyticsReader
    {
        private bool _disposed;

        public void Authorize()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ValidateAccess(context, fields);
            if (endpoint.Envelopes is IRepositoryAccessGuard guard) guard.BeforeIndexedRead();
        }

        public bool IsCurrent(long version)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ReferenceEquals(store, endpoint.Indexes) && endpoint.Capture() == version;
        }

        public ValueTask<IAnalyticsView> CaptureAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Authorize();
            var version = endpoint.Capture() ?? throw new AnalyticsConcurrencyException();
            if (!ReferenceEquals(store, endpoint.Indexes))
                throw new InvalidOperationException("The committed index is unavailable.");
            // Null also means the bounded change log overflowed. Refresh the
            // entire selection in that case. A delta always includes all changed
            // keys, even if their current values no longer match the filter.
            var pending = changes?.Pending(version);
            var selection = store.SelectScalarRows(pending is null ? exact : []);
            if (!IsCurrent(version)) throw new AnalyticsConcurrencyException();
            return ValueTask.FromResult<IAnalyticsView>(new View(this, version, selection, pending));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            changes?.Dispose();
        }

        private sealed class View(Reader reader, long version, SearchScalarSelection selection,
            string[]? pending) : IAnalyticsView
        {
            private bool _closed, _visited;
            public long Version => version;
            public bool IsSnapshot => pending is null;
            public int RecordCount => selection.Total;
            public int CandidateCount => pending?.Length ?? selection.Count;

            public void Visit(Action<string, object?[]?> receive, CancellationToken cancellationToken)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                ArgumentNullException.ThrowIfNull(receive);
                if (_visited) throw new InvalidOperationException("This view was already read.");
                cancellationToken.ThrowIfCancellationRequested();
                reader.Authorize();
                if (!reader.IsCurrent(version)) throw new AnalyticsConcurrencyException();
                reader.Visit(selection, pending, receive, cancellationToken);
                _visited = true;
            }

            public bool TryAccept()
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                _closed = true;
                return reader.Accept(version, _visited);
            }

            public void Dispose() => _closed = true;
        }

        private bool Accept(long version, bool visited)
        {
            if (columns.Length > 0 && !visited)
                throw new InvalidOperationException("The projected records were not read.");
            Authorize();
            return IsCurrent(version) && (changes?.Acknowledge(version) ?? true);
        }

        private void Visit(SearchScalarSelection selection, string[]? pending,
            Action<string, object?[]?> receive, CancellationToken token)
        {
            // Allocate only after the caller checked the candidate budget. Hold
            // immutable scalar handles, never invoke the consumer inside the lock.
            var rows = store.TryCaptureScalarRows(selection, pending, token) ?? throw new AnalyticsConcurrencyException();
            var values = new object?[columns.Length];
            foreach (var (id, row) in rows)
            {
                token.ThrowIfCancellationRequested();
                if (row.Values.IsEmpty)
                {
                    if (pending is null) throw new InvalidDataException("An indexed row was missing.");
                    receive(id, null);
                    continue;
                }
                for (int i = 0; i < columns.Length; i++)
                {
                    var column = columns[i];
                    var value = row.Get(column.Slot);
                    values[i] = value is not null && column.EnumType is not null
                        ? Enum.ToObject(column.EnumType, value) : value;
                }
                receive(id, values);
            }
        }
    }
}
