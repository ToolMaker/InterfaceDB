// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Queries;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;

namespace InterfaceDB.Engine.Indexes;

internal interface IIndexSnapshotReader
{
    KeyValuePair<string, SearchScalarRow>[] CaptureScalarRows();
    KeyValuePair<string, SearchScalarRow>[]? TryCaptureScalarRows(
        SearchScalarSelection selection, string[]? changes, CancellationToken token);
    void ReadScalarRows(ReadOnlySpan<string> keys, Span<SearchScalarRow> destination);
    SearchScalarSelection SelectScalarRows(ReadOnlySpan<(int Slot, object Value)> exact);
}

internal interface IIndexDocuments<TContract>
    where TContract : class
{
    SearchColumn? Column(string name);
    SearchWriteCapture<TContract>? BeginCapture(CancellationToken token);
    void PrepareDocuments(TContract entity, string? key, CancellationToken token);
    bool HasDocuments { get; }
    IReadOnlyList<Type> CatalogTypes { get; }
    bool IsValidCatalogRow(object?[] values);
}

internal interface IRankedSearchIndex<TContract>
    where TContract : class
{
    IReadOnlyList<IndexHit> Select(MultiIndexQuery<TContract> request, IMultiIndexRanker? ranker, CancellationToken token,
        IReadOnlySet<string>? visible = null, Func<bool>? isCurrent = null, WordTerm[]?[]? snapshotTerms = null);
    string Describe(MultiIndexQuery<TContract> request, bool ranked);
    WordTerm[]?[]? PrepareSnapshotWords(MultiIndexQuery<TContract> request, CancellationToken token);
    bool HasSelectiveAccess(Expression<Func<TContract, bool>> predicate, int limit);
    bool HasDenseWord(string property, string word, OrderField[] order, int size, int maximum);
}

internal interface IRelationshipSearchIndex<TContract>
    where TContract : class
{
    int IndexedObjectCount { get; }
    int ExactSlot(string path, Type type);
    RelationshipFilter SelectForRelationship(Expression<Func<TContract, bool>>? predicate,
        OwnershipCheck[] scope, RelationshipOptions limits, CancellationToken token);
    IReadOnlyCollection<string> CopyRelationshipKeys(RelationshipFilter local, RelationshipOptions limits,
        CancellationToken token);
    RelationshipSlice SelectLinkedKeys(int slot, HashSet<string>? filter, HashSet<object>? allowed,
        RelationshipOptions limits, CancellationToken token);
    RelationshipSlice SelectFromPosting(RelationshipFilter localFilter, IRelationshipSearchIndex<TContract> keys,
        int slot, HashSet<object>? allowed, RelationshipOptions limits, CancellationToken token);
}

internal interface ITypedSearchIndex<TContract> : IRuntimeSearchIndexStore, IIndexSnapshotReader, IIndexDocuments<TContract>,
    IRankedSearchIndex<TContract>, IRelationshipSearchIndex<TContract>
    where TContract : class
{
    void Clear();
    void Upsert(string physicalKey, TContract entity);
    void UpsertProjected(string physicalKey, TContract entity, CancellationToken token);
    object?[] ExtractValues(TContract entity, string? physicalKey = null, CancellationToken token = default);
    void UpsertDecodedValues(string physicalKey, object?[] values);
    object?[] PrepareCapturedValues(object?[] values);
    IReadOnlyDictionary<string, object?[]> GetValuesSnapshot();
    HashSet<string>? TryEvaluate(Expression<Func<TContract, bool>> expression);
    HashSet<string>? TryEvaluateBounded(Expression<Func<TContract, bool>> expression, int maximumEstimate);
    HashSet<string>? TryFilterIndexedText(Expression<Func<TContract, bool>> predicate,
        CancellationToken cancellationToken, int concurrency = 1, IReadExecutionPolicy? executionPolicy = null);
    SearchQueryPlanExplanation? ExplainIndexedText(Expression<Func<TContract, bool>> predicate);
    SearchQueryPlanExplanation ExplainPlan(Expression<Func<TContract, bool>> expression);
}
