// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

internal sealed partial class SearchIndexStore<TContract> where TContract : class
{
    private readonly SearchColumn?[]? _columns;
    private readonly Type[]? _catalogTypes;
    public IReadOnlyList<Type> CatalogTypes => _catalogTypes ?? _valueTypes;
    public bool HasDocuments => _columns is not null;
    public SearchColumn? Column(string name) => _columns?.FirstOrDefault(c => c?.Field.Path == name);
    public SearchWriteCapture<TContract>? BeginCapture(CancellationToken token)
        => _columns is null ? null : new(this, token);

    private byte[] DocumentSchema(byte[] scalarSchema)
    {
        if (_columns is null) return scalarSchema;
        var builder = new StringBuilder(Convert.ToHexString(scalarSchema)).Append('|').Append(WordAnalyzer.Version).Append("|logical-stamp-1");
        foreach (var column in _columns)
            if (column is not null)
                builder.Append('|').Append(column.Slot).Append('|').Append(JsonSerializer.Serialize(column.Space?.Model))
                    .Append(_catalogTypes![column.Slot] == typeof(CompressedIndexDocument) ? "|gzip-text-1" : "");
        return SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    public void PrepareDocuments(TContract entity, string? key, CancellationToken token)
    {
        if (_columns is null) return;
        foreach (var column in _columns)
            if (column is not null) _ = ReadDocument(column, entity, key, token);
    }

    private SearchDocument ReadDocument(SearchColumn column, TContract entity, string? key, CancellationToken token)
    {
        var capture = SearchWriteCapture<TContract>.For(this);
        string? stamp = column.Field.Encoded && entity is IEncodedSearchFields fields
            ? fields.Fingerprint(column.Field.Path) : null;
        if (stamp is not null)
        {
            if (capture?.Find(column.Slot, stamp) is { } prepared) return prepared;
            if (key is not null)
            {
                _lock.EnterReadLock();
                try
                {
                    if (_rows.TryGetValue(key, out var row) && row.Document(column.Slot) is { } stored && stored.Stamp == stamp)
                        return stored;
                }
                finally { _lock.ExitReadLock(); }
            }
        }
        var value = (string?)column.Field.Getter(entity);
        if (!column.Field.Encoded && capture is not null)
        {
            if (capture.FindValue(column.Slot, value) is { } known) return known;
            if (key is not null)
            {
                SearchDocument? previous;
                _lock.EnterReadLock();
                try { previous = _rows.TryGetValue(key, out var row) ? row.Document(column.Slot) : null; }
                finally { _lock.ExitReadLock(); }
                if (previous is not null && (column.KeepScalar ? previous.Scalar == value : previous.Stamp == column.LogicalStamp(value)))
                {
                    capture.Reuse(column.Slot, value, previous);
                    return previous;
                }
            }
        }
        return capture?.Capture(column, value, stamp) ?? column.Project(value, stamp, token);
    }

    private object? PrepareValue(int slot, object? value)
    {
        if (_columns?[slot] is not { } column) return SearchScalarValues.NormalizeValue(value);
        if (value is SearchDocument document) return document;
        if (value is not null and not string) throw new InvalidDataException("Invalid indexed string value.");
        return SearchWriteCapture<TContract>.For(this)?.Capture(column, (string?)value, null)
            ?? column.Project((string?)value, null, default);
    }

    public bool IsValidCatalogRow(object?[] values)
    {
        if (_columns is null) return true;
        if (values.Length != _columns.Length) return false;
        try
        {
            foreach (var column in _columns)
            {
                if (column is null) continue;
                if (values[column.Slot] is not SearchDocument doc) return false;
                column.Validate(doc);
            }
            return true;
        }
        catch (InvalidDataException) { return false; }
    }
}
