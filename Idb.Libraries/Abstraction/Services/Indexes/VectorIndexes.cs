// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Exact is the default. Approximate selection must be explicitly allowed by the request.</summary>
public enum VectorPrecision { Exact, Approximate }

/// <summary>One column in one authorized index. The returned index belongs to that column.</summary>
public sealed record VectorIndexDefinition(Type Contract, string Property, EmbeddingModel Model, bool Protected);

/// <summary>Register independently, or alongside IPropertyIndexFactory on the same factory.</summary>
public interface IVectorIndexFactory
{
    bool SupportsProtectedInput => false;
    string? PreferredStrategy => null;
    string Version => GetType().AssemblyQualifiedName!;
    IVectorIndex Create(VectorIndexDefinition definition);
}

/// <summary>Optional non-paged selection. Apply the same eligibility, precision and ordering rules as Select.</summary>
public interface IDirectVectorSelection
{
    VectorSelection SelectDirect(IVectorCandidates eligible, ReadOnlyMemory<float> query, int nearest,
        CancellationToken cancellationToken);
}

/// <summary>
/// A store-owned capability. Updates are serialized with committed index mutations and rebuilds.
/// Selection may overlap updates. Use the supplied immutable eligible view for this call only.
/// Keys are private engine identifiers. Never log them, coordinates or queries.
/// </summary>
public interface IVectorIndex : IDisposable
{
    VectorPrecision Precision { get; }
    void Upsert(string key, ReadOnlyMemory<float> vector);
    void Remove(string key);
    void Clear();
    VectorSelection Select(IVectorCandidates eligible, ReadOnlyMemory<float> query, int nearest,
        CancellationToken cancellationToken);
}

/// <summary>Eligible vectors only. A stateful algorithm must constrain traversal before taking its nearest results.</summary>
public interface IVectorCandidates : IEnumerable<VectorCandidate>
{
    int UpperBound { get; }
    bool TryGetVector(string key, out ReadOnlyMemory<float> vector);
}

public readonly record struct VectorCandidate(string Key, ReadOnlyMemory<float> Vector)
{
    public override string ToString() => "Eligible vector";
}

public readonly record struct VectorNeighbour(string Key, double Score)
{
    public override string ToString() => "Vector neighbour";
}

/// <summary>Native scores in best-first order with ordinal key ties. Report actual distance evaluations.</summary>
public sealed record VectorSelection(IReadOnlyList<VectorNeighbour> Neighbours, long DistanceEvaluations);
