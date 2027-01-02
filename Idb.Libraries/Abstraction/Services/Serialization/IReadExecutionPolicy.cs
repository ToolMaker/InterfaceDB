// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Reads;

/// <summary>Independent CPU work that has already passed the repository's safety checks.</summary>
public enum ReadWorkKind
{
    EnvelopeMaterialization,
    IndexedTextFilter
}

/// <summary>Inputs for one bounded read window. Degrees include the original operation.
/// AvailableDegree is an estimate based on worker availability, not CPU utilization.</summary>
public readonly record struct ReadWorkload(
    ReadWorkKind Kind, int ItemCount, int MaximumDegree, int AvailableDegree, bool HighMemoryLoad);

/// <summary>Chooses how many workers to use for an eligible read window.
/// Implementations must be fast, thread-safe and independent of repository state.
/// A result of one runs sequentially. The engine enforces its own hard bounds.</summary>
public interface IReadExecutionPolicy
{
    int SelectDegree(in ReadWorkload workload);
}
