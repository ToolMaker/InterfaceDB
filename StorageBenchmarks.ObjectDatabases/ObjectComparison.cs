// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;

namespace InterfaceDB.Development.Benchmarks.ObjectDatabases;

// The two comparison drivers own different record types. Both request complete,
// detached records and keep their own timers, expectations and checksums.
public interface IComparisonRow
{
    string Id { get; }
    string Name { get; }
    int Age { get; }
    string Role { get; }
    string Content { get; }
    long Revision { get; }
}

public delegate T Materialize<out T>(string id, string name, int age, string role, string content, long revision);

public enum ObjectQuery
{
    Exact, Range, Prefix, Suffix, OrdinalPrefix, OrdinalSuffix, Contains, Conjunction, All
}

public enum EditCondition
{
    ExistingKey,
    NextRevision
}

public interface IObjectComparisonEngine
{
    string Name { get; }
    string Storage { get; }
    string Durability { get; }
    IReadOnlyList<Assembly> Assemblies { get; }
    ValueTask<IObjectComparisonStore<T>> OpenAsync<T>(string path, Materialize<T> create)
        where T : IComparisonRow;
}

public interface IObjectComparisonStore<T> : IDisposable where T : IComparisonRow
{
    bool Exists(string id);
    List<T> Read(ObjectQuery query, string id);
    ValueTask InsertAsync(IReadOnlyList<T> rows);
    ValueTask<bool> UpdateAsync(IReadOnlyList<T> rows, EditCondition condition);
    ValueTask<bool> DeleteAsync(string id, long? expectedRevision);
    IndexInspection Inspect();
}

public sealed record IndexInspection(string[] Fields, IReadOnlyDictionary<string, string> AccessPaths);

internal static class Fixture
{
    internal const int MinimumAge = 75;
    internal const int StudentAge = 40;
    internal const string Student = "student";
    internal const string Prefix = "customer-00000";
    internal const string PrefixEnd = "customer-00001";
    internal const string Suffix = "special-tail";
    internal const string Needle = "rare-needle";

    internal static bool Allows(long stored, long incoming, EditCondition condition) => condition switch
    {
        EditCondition.ExistingKey => true,
        EditCondition.NextRevision => incoming > 0 && stored == incoming - 1,
        _ => throw new ArgumentOutOfRangeException(nameof(condition))
    };
}
