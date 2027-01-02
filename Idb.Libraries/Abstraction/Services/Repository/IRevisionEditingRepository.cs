// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;

namespace InterfaceDB.Repositories;

public interface IRevisionEditingRepository<TContract> where TContract : class, IStoredContract<TContract>
{
    RetainedVersionCapability RetainedVersions { get; }
    RetainedVersionStatistics RetentionStatistics { get; }
    ValueTask<IRevisionEditSession<TContract>> BeginEditAsync(string physicalKey, CancellationToken cancellationToken = default);
}

public static class RevisionEditingExtensions
{
    public static ValueTask<IRevisionEditSession<TContract>> BeginEditAsync<TContract>(this IRepository<TContract> repository,
        string physicalKey, CancellationToken cancellationToken = default) where TContract : class, IStoredContract<TContract>
        => repository is IRevisionEditingRepository<TContract> editing
            ? editing.BeginEditAsync(physicalKey, cancellationToken)
            : throw new NotSupportedException("This repository does not support local retained editing.");
}
