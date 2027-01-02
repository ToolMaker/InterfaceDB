// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>Delivery stopped. Some backing writes may have committed. Reconcile before reopening.</summary>
public sealed class MemoryPersistenceException(string target, int completedTargets, int completedChangesOnTarget,
    bool acceptedInMemory, Exception cause)
    : IOException("Memory repository delivery failed. Check the backing stores before retrying.", cause)
{
    public string Target { get; } = target;
    public int CompletedTargets { get; } = completedTargets;
    public int CompletedChangesOnTarget { get; } = completedChangesOnTarget;
    public bool AcceptedInMemory { get; } = acceptedInMemory;
}

/// <summary>The request exceeded an admission limit and was rejected before publication.</summary>
public sealed class MemoryRepositoryLimitException(string limit)
    : InvalidOperationException($"The memory repository limit '{limit}' would be exceeded.")
{
    public string Limit { get; } = limit;
}
