// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

/// <summary>Available physical access paths. Eligibility, merging and page boundaries remain engine-owned.</summary>
[Flags]
public enum IndexPageAccess
{
    None = 0,
    RetainedResults = 1,
    OrderedSeek = 2,
    Positional = 4,
    Native = 8
}

public enum IndexPageRole { Filter, Match, Order }

/// <summary>Safe input to an index strategy. Clause is zero-based for matches and -1 otherwise.</summary>
public sealed record IndexPageRequest(Type Contract, string Property, SearchIndexMode Mode, IndexPageRole Role,
    int Clause, IndexPageAccess Available, int PageSize, int MaximumCandidates, int Nearest, bool Resuming);

/// <summary>Request a supported access path and optionally restrict the native provider batch size.</summary>
public sealed record IndexPageDelivery(IndexPageAccess Access, int? BatchSize = null);

/// <summary>Choose physical retrieval independently for an index. Return null to decline before the first read.</summary>
public interface IIndexPageStrategy
{
    string Name { get; }
    string Version => GetType().AssemblyQualifiedName!;
    IndexPageDelivery? Plan(IndexPageRequest request);
}

/// <summary>Per-input diagnostics omit record identities, query values and provider continuation state.</summary>
public sealed record IndexPageDecision(string Property, SearchIndexMode Mode, IndexPageRole Role, int Clause,
    string Strategy, IndexPageAccess Access, bool FellBack, int Batches);
