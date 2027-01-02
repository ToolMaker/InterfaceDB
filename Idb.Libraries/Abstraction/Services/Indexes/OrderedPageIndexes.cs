// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Optional ordered capability. Create a new empty index per owner and sort layout.</summary>
public interface IOrderedPageIndexFactory
{
    bool SupportsProtectedInput => false;
    string? PreferredStrategy => null;
    string Version => GetType().AssemblyQualifiedName!;
    IOrderedPageIndex Create(IComparer<OrderedIndexEntry> comparer);
}

/// <summary>Store-owned ordered index. Initial population is private. Once published,
/// reads and mutations run under the owner's read/write lock.
/// Seek must start strictly after the supplied tuple, without walking the previous prefix.</summary>
public interface IOrderedPageIndex : IDisposable
{
    void Add(OrderedIndexEntry entry);
    void Remove(OrderedIndexEntry entry);
    IEnumerable<OrderedIndexEntry> SeekAfter(OrderedIndexEntry? exclusive);
}

/// <summary>Borrowed key and scalar order values, for use only inside the index.</summary>
public sealed class OrderedIndexEntry
{
    internal OrderedIndexEntry(string key, object?[] values) { Key = key; Values = Array.AsReadOnly(values); }
    public string Key { get; }
    public IReadOnlyList<object?> Values { get; }
    public override string ToString() => "Ordered index entry";
}
