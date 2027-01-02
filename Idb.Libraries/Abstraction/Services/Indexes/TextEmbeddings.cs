// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Model and data revision. Cosine stores unit vectors, Euclidean stores original coordinates.</summary>
public sealed record EmbeddingModel(string Name, string Version, int Dimensions,
    VectorMetric Metric = VectorMetric.CosineSimilarity);

public enum VectorMetric { CosineSimilarity, EuclideanDistance }

/// <summary>A thread-safe provider selected by the application. InterfaceDB has no
/// default external embedding service. The returned memory is borrowed for this call.</summary>
public interface ITextEmbeddingProvider
{
    EmbeddingModel Model { get; }
    /// <summary>Explicitly accept protected text in this process without forwarding it.</summary>
    bool SupportsProtectedInput => false;
    ReadOnlyMemory<float> Embed(string text, CancellationToken cancellationToken);
}

/// <summary>Optionally select different embedding providers by contract and property.
/// A null result disables the vector branch on that property.</summary>
public interface ITextEmbeddingResolver
{
    ITextEmbeddingProvider? Resolve(Type contract, string property);
}
