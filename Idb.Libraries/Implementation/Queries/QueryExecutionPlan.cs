// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;

namespace InterfaceDB.Repositories;

/// <summary>Immutable structural plan. The engine binds fresh parameters, cost limits and permissions on every call.</summary>
public sealed class QueryExecutionPlan
{
    internal QueryExecutionPlan(string fingerprint, QueryShape shape, QueryPlanPolicy policy,
        OrderField[] order, string[] properties, byte[] program,
        SearchIndexDefinition[]? projection, EmbeddingModel?[]? models)
    {
        Fingerprint = fingerprint;
        Shape = shape;
        Policy = policy;
        Order = order;
        Properties = properties;
        _program = program;
        Projection = projection;
        Models = models;
    }

    public string Fingerprint { get; }
    public QueryShape Shape { get; }
    public QueryPlanPolicy Policy { get; }
    internal OrderField[] Order { get; }
    internal string[] Properties { get; }
    internal SearchIndexDefinition[]? Projection { get; }
    internal EmbeddingModel?[]? Models { get; }
    // The stack program consumes matches by clause ordinal, preserving grouping and precedence.
    private readonly byte[] _program;
    internal const byte And = 16, Or = 17, Xor = 18;

    internal bool Includes(IReadOnlyList<IndexMatch> matches)
    {
        if (_program.Length <= 1) return true;
        int mask = 0;
        foreach (var match in matches) mask |= 1 << match.Clause;
        return Includes(mask);
    }

    internal bool Includes(int mask)
    {
        if (mask == 0) return false;
        if (_program.Length <= 1) return true;
        Span<bool> stack = stackalloc bool[16];
        int size = 0;
        foreach (var instruction in _program)
        {
            if (instruction < 16) stack[size++] = (mask & (1 << instruction)) != 0;
            else
            {
                var right = stack[--size];
                ref bool left = ref stack[size - 1];
                left = instruction switch { And => left & right, Or => left | right, _ => left ^ right };
            }
        }
        return stack[0];
    }
}

/// <summary>Bounded FIFO cache. Single construction per concurrent miss, no entity or closure ownership.</summary>
public sealed class QueryPlanCache : IQueryPlanCache
{
    private readonly int _capacity;
    private readonly Dictionary<string, QueryExecutionPlan> _plans = new(StringComparer.Ordinal);
    private readonly Queue<string> _keys = new();
    private readonly object _gate = new();
    private long _hits, _misses, _compilations, _evictions;

    public QueryPlanCache(int capacity = 256) => _capacity = capacity is >= 1 and <= 65536
        ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));

    public QueryExecutionPlan GetOrAdd(string fingerprint, Func<QueryExecutionPlan> compile, out bool hit)
    {
        lock (_gate)
        {
            if (_plans.TryGetValue(fingerprint, out var existing))
            {
                hit = true;
                _hits++;
                return existing;
            }
            hit = false;
            _misses++;
            var plan = compile();
            _compilations++;
            if (_keys.Count >= _capacity)
            {
                _plans.Remove(_keys.Dequeue());
                _evictions++;
            }
            _keys.Enqueue(fingerprint);
            _plans.Add(fingerprint, plan);
            return plan;
        }
    }

    public QueryPlanStatistics Statistics
    {
        get { lock (_gate) return new(_hits, _misses, _compilations, _hits, _evictions, _plans.Count); }
    }
}
