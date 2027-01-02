// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>
/// An unchanged stored envelope decodes to the same searchable scalar values
/// across reads, for every authorized reader of the same partition. Opt in only
/// for deterministic, thread-safe decoders without read side effects or any
/// caller-dependent transformation. This permits retaining the plain indexed
/// scalar values in memory across repository sessions.
/// </summary>
public interface IStableIndexValueDecoder
{
    bool SupportsRetainedIndexValues { get; }
}
