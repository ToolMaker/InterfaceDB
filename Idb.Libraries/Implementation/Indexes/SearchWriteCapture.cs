// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

// This scope is per save (including a whole batch) and flows through staged
// provider work. A key alone can never select a prepared value. Match either
// the exact accepted string or the digest of its independently encoded field.
// No prepared postings enter the resident view until committed publication.
internal sealed class SearchWriteCapture<T> : IDisposable where T : class
{
    private static readonly AsyncLocal<SearchWriteCapture<T>?> Active = new();
    private readonly SearchWriteCapture<T>? _previous;
    private readonly IIndexDocuments<T> _owner;
    private readonly CancellationToken _token;
    private readonly ConcurrentDictionary<(int Slot, string? Text), SearchDocument> _values = new();
    private readonly ConcurrentDictionary<(int Slot, string Stamp), SearchDocument> _frames = new();
    private volatile bool _closed;

    internal SearchWriteCapture(IIndexDocuments<T> owner, CancellationToken token)
    {
        _owner = owner;
        _token = token;
        _previous = Active.Value;
        Active.Value = this;
    }

    internal static SearchWriteCapture<T>? For(IIndexDocuments<T> store)
        => Active.Value is { } capture && !capture._closed && ReferenceEquals(store, capture._owner) ? capture : null;

    internal SearchDocument Capture(SearchColumn column, string? text, string? stamp)
    {
        var doc = _values.GetOrAdd((column.Slot, text), static (k, arg) =>
            arg.Column.Project(k.Text, null, arg.Token), (Column: column, Token: _token));
        return stamp is null ? doc : _frames.GetOrAdd((column.Slot, stamp),
            static (key, document) => document with { Stamp = key.Stamp }, doc);
    }

    internal SearchDocument? Find(int slot, string stamp) => _frames.GetValueOrDefault((slot, stamp));

    internal SearchDocument? FindValue(int slot, string? text) => _values.GetValueOrDefault((slot, text));

    internal void Reuse(int slot, string? value, SearchDocument document)
        => _values.TryAdd((slot, value), document);

    internal static void Resolved(T accepted, string key)
    {
        if (Active.Value is { } capture && !capture._closed)
            capture._owner.PrepareDocuments(accepted, key, capture._token);
    }

    internal static void Encoded(string field, string? value, byte[] bytes)
    {
        if (Active.Value is { } capture && !capture._closed && capture._owner.Column(field) is { } column)
            capture.Capture(column, value, SearchDocument.Digest(bytes));
    }

    public void Dispose()
    {
        _closed = true;
        Active.Value = _previous;
        _values.Clear();
        _frames.Clear();
    }
}
