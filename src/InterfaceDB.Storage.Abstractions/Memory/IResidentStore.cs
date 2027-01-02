// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Memory;

/// <summary>Immutable metadata used to index one resident snapshot. The provider never decodes its contents.</summary>
public interface IResidentRecord
{
    string Key { get; }
    string Group { get; }
    int ByteLength { get; }
}

public interface IResidentChange<out TRecord> where TRecord : class, IResidentRecord
{
    string Key { get; }
    TRecord? Record { get; }
}

/// <summary>Each invocation creates an independent, empty store, including during startup retries.</summary>
public interface IResidentStoreFactory
{
    IResidentStore<TRecord> Create<TRecord>() where TRecord : class, IResidentRecord;
}

/// <summary>
/// One writer with concurrent readers. Callers validate capacity, unique keys, revisions and
/// group identity before Apply. A null record deletes an existing physical key. Each read must
/// see either the entire previous batch or the entire published one.
/// </summary>
public interface IResidentStore<TRecord> where TRecord : class, IResidentRecord
{
    (int Count, long Bytes) State { get; }
    TRecord? Find(string key);
    bool Exists(string key);
    int GroupCount(string logicalKey);
    TRecord[] Select(string key);
    /// <summary>Same snapshot and ordering as Select(key).FirstOrDefault(), including logical groups.</summary>
    TRecord? SelectFirst(string key) => Select(key).FirstOrDefault();
    TRecord[] Capture();
    void Seed(TRecord record);
    void Apply<TChange>(ReadOnlySpan<TChange> changes) where TChange : IResidentChange<TRecord>;
    void Clear();
}
