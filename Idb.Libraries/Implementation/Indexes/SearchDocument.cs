// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

// Optional scalar, distinct normalized terms and model coordinates. In
// particular, a vector or word-only index never retains the original body.
internal sealed record SearchDocument(string? Scalar, string[]? Words, float[]? Vector, string? Stamp)
{
    internal static string Digest(ReadOnlySpan<byte> encoded) => Convert.ToHexString(SHA256.HashData(encoded));
    public override string ToString() => "Indexed document";
}

// The proxy can prove the stored bytes have not changed without opening a field.
internal interface IEncodedSearchFields
{
    string? Fingerprint(string property);
}

internal sealed class SearchColumn : IDisposable
{
    internal SearchIndexDefinition Field { get; }
    internal int Slot { get; }
    internal FullTextIndex? Words { get; }
    internal VectorSpace? Space { get; }
    internal IVectorIndex? Vectors { get; }
    internal bool KeepScalar => (Field.Mode & SearchIndexMode.All) != 0;
    private HashSet<string>? _snapshotWords;
    private bool _hasPrefix;

    // A private, single-query index only needs postings for requested words.
    // Any prefix clause needs the original vocabulary and expansion limits.
    internal void IncludeSnapshotWords(WordTerm[] terms)
    {
        if (_hasPrefix) return;
        foreach (var term in terms)
        {
            if (term.Prefix)
            {
                _hasPrefix = true;
                _snapshotWords = null;
                return;
            }
            (_snapshotWords ??= new(StringComparer.Ordinal)).Add(term.Word);
        }
    }

    internal SearchColumn(Type contract, SearchIndexDefinition field, int slot, SearchIndexServices services)
    {
        Field = field;
        Slot = slot;
        if ((field.Mode & SearchIndexMode.Vector) != 0)
        {
            var provider = services.Resolver is null ? services.Embeddings : services.Resolver.Resolve(contract, field.Path);
            if (provider is not null)
            {
                Space = new(provider, field.Protected);
                var factory = services.VectorFactory;
                if (field.Protected && !factory.SupportsProtectedInput)
                    throw new InvalidOperationException("The configured vector index does not accept protected inputs.");
                Vectors = factory.Create(new(contract, field.Path, Space.Model, field.Protected))
                    ?? throw new InvalidOperationException("The vector factory returned no index.");
            }
        }
        try
        {
            if ((field.Mode & SearchIndexMode.FullText) != 0) Words = new(services.Properties);
        }
        catch { Vectors?.Dispose(); throw; }
    }

    // Only derived-only text needs a digest. An exact/prefix index already
    // owns the original string and can compare it directly.
    internal string? LogicalStamp(string? input) => Field.Encoded || KeepScalar || input is null ? null :
        SearchDocument.Digest(System.Runtime.InteropServices.MemoryMarshal.AsBytes(input.AsSpan()));

    internal SearchDocument Project(string? input, string? stamp, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return new(KeepScalar ? input : null, Words is null || input is null ? null : WordAnalyzer.Words(input, token, _snapshotWords),
            Space is null || string.IsNullOrWhiteSpace(input) ? null : Space.Encode(input, token), stamp ?? LogicalStamp(input));
    }

    internal void Validate(SearchDocument document)
    {
        if ((!KeepScalar && document.Scalar is not null) || (document.Vector is not null && Space is null)
            || (document.Words is not null && Words is null)
            || (document.Stamp is not null && (document.Stamp.Length != 64 || !Field.Encoded && KeepScalar)))
            throw new InvalidDataException("Unexpected index column data.");
        if (document.Words is { } terms &&
            (terms.Any(string.IsNullOrEmpty) || terms.Distinct(StringComparer.Ordinal).Count() != terms.Length))
            throw new InvalidDataException("Stored index terms must be unique and nonempty.");
        if (document.Vector is { } coordinates) Space!.Validate(coordinates);
    }

    internal void Replace(string key, SearchDocument? previous, SearchDocument? next)
    {
        if (ReferenceEquals(previous, next)) return;
        if (!ReferenceEquals(previous?.Vector, next?.Vector))
        {
            if (next?.Vector is { } vector) Vectors!.Upsert(key, vector);
            else if (previous?.Vector is not null) Vectors!.Remove(key);
        }
        if (Words is null) return;
        if (previous?.Words is { } prior) Words.Remove(key, prior);
        if (next?.Words is { } terms) Words.Add(key, terms);
    }

    internal void Clear()
    {
        Vectors?.Clear();
        Words?.Clear();
    }

    public void Dispose()
    {
        try { Vectors?.Dispose(); }
        finally { Words?.Dispose(); }
    }
}
