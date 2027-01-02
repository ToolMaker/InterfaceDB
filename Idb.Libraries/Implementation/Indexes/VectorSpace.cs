// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Numerics;

namespace InterfaceDB.Engine.Indexes;

// Exact reference search. Never call a model while holding a postings lock.
internal sealed class VectorSpace
{
    private readonly ITextEmbeddingProvider _provider;
    internal EmbeddingModel Model { get; }

    internal VectorSpace(ITextEmbeddingProvider provider, bool protectedText)
    {
        _provider = provider;
        if (protectedText && !provider.SupportsProtectedInput)
            throw new InvalidOperationException("Protected text requires a local provider that accepts protected input.");
        Model = provider.Model;
        if (Model is null || string.IsNullOrWhiteSpace(Model.Name) || Model.Name.Length > 512 ||
            string.IsNullOrWhiteSpace(Model.Version) || Model.Version.Length > 256 ||
            !Enum.IsDefined(Model.Metric) || Model.Dimensions is < 1 or > 65_536)
            throw new InvalidOperationException("The embedding model description is invalid.");
    }

    internal float[] Encode(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Model != _provider.Model) throw new InvalidOperationException("The embedding model changed. Reopen and rebuild the index.");
        ReadOnlyMemory<float> borrowed;
        if (InterfaceDB.Repositories.PageMeasurement.Current is { } page)
            Interlocked.Increment(ref page.ModelCalls);
        try { borrowed = _provider.Embed(text, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A provider exception may include the request text.
            throw new InvalidOperationException("The configured embedding provider could not encode the text.");
        }
        token.ThrowIfCancellationRequested();
        if (borrowed.Length != Model.Dimensions || Model != _provider.Model)
            throw new InvalidDataException("The embedding does not match the declared model.");
        var vector = borrowed.ToArray();
        double length = NormSquared(vector);
        if (Model.Metric == VectorMetric.CosineSimilarity)
        {
            if (length == 0) throw new InvalidDataException("Cosine similarity requires nonzero embeddings.");
            var factor = 1 / Math.Sqrt(length);
            for (int i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] * factor);
        }
        return vector;
    }

    internal void Validate(float[] vector)
    {
        if (vector.Length != Model.Dimensions) throw new InvalidDataException("Incompatible stored vector dimensions.");
        var length = NormSquared(vector);
        if (Model.Metric == VectorMetric.CosineSimilarity && Math.Abs(length - 1) > 1e-5)
            throw new InvalidDataException("The stored cosine vector was not normalized.");
    }

    private static double NormSquared(float[] values)
    {
        double length = 0;
        foreach (var x in values) length += (double)x * x;
        if (!double.IsFinite(length)) throw new InvalidDataException("Embedding values must be finite.");
        return length;
    }

    // Accumulate widened products. Multiplying large finite coordinates as
    // floats first could introduce infinity in the distance calculation.
    internal static double Measure(ReadOnlySpan<float> a, ReadOnlySpan<float> b, VectorMetric metric)
    {
        if (a.Length != b.Length) throw new InvalidDataException("Incompatible vector dimensions.");
        bool cosine = metric == VectorMetric.CosineSimilarity;
        int i = 0;
        double sum = 0;
        if (Vector.IsHardwareAccelerated && a.Length >= Vector<float>.Count)
        {
            var lo = Vector<double>.Zero;
            var hi = Vector<double>.Zero;
            for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                Vector.Widen(new Vector<float>(a[i..]), out var a0, out var a1);
                Vector.Widen(new Vector<float>(b[i..]), out var b0, out var b1);
                if (cosine) { lo += a0 * b0; hi += a1 * b1; }
                else { lo += (a0 - b0) * (a0 - b0); hi += (a1 - b1) * (a1 - b1); }
            }
            sum = Vector.Sum(lo + hi);
        }
        for (; i < a.Length; i++)
        {
            double x = a[i], y = b[i];
            sum += cosine ? x * y : (x - y) * (x - y);
        }
        return cosine ? Math.Clamp(sum, -1, 1) : Math.Sqrt(sum);
    }
}
