// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>Holds cross-instance/process coordination throughout validation and atomic replacement.</summary>
public interface IConditionalFileWriteCoordinator : IFileWriteCoordinator
{
    /// <summary>True when preparation may finish without creating a proposal file.</summary>
    bool SupportsNoChange => false;

    /// <summary>True when InspectCommittedAsync captures a retained version under the write lock.</summary>
    bool SupportsRetainedCapture => false;

    /// <summary>True if the coordinator performs a full file flush before durable publication.
    /// Other coordinators retain the proposal writer's write-through request.</summary>
    bool FlushesDurableProposals => false;

    ValueTask<bool> CommitEnvelopeAsync(string payloadPath, bool delete,
        Func<string?, string, CancellationToken, ValueTask> prepareAsync,
        CancellationToken cancellationToken = default, Action? afterCommit = null);

    ValueTask<bool> CommitEnvelopeAsync(string payloadPath, bool delete,
        Func<string?, string, CancellationToken, ValueTask> prepareAsync,
        CancellationToken cancellationToken, Action? afterCommit, Func<bool>? shouldCommit)
        => shouldCommit is null ? CommitEnvelopeAsync(payloadPath, delete, prepareAsync, cancellationToken, afterCommit)
            : throw new NotSupportedException("This file coordinator does not support no-change decisions.");

    ValueTask InspectCommittedAsync(string payloadPath, Func<string?, CancellationToken, ValueTask> inspect,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This file coordinator does not support retained capture.");
}

/// <summary>Optional lease for multiple conditional proposals under one writer reservation.</summary>
public interface IFileWriterBatchSource : IConditionalFileWriteCoordinator
{
    ValueTask<IFileWriterBatch> AcquireWriterBatchScopeAsync(CancellationToken cancellationToken);
}

public interface IFileWriterBatch : IAsyncDisposable
{
    ValueTask<bool> CommitEnvelopeAsync(string path, bool delete,
        Func<string?, string, CancellationToken, ValueTask> prepare, CancellationToken token,
        Action? afterCommit, Func<bool>? shouldCommit = null);
}
