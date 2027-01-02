// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>Opt-in providers check all supplied revisions and commit one bounded window atomically.</summary>
internal interface IConditionalBatchStorage
{
    int MaximumConditionalBatchSize { get; }
    // Zero means that separate saves must stay independent.
    int MaximumConditionalBatchBytes => 0;
}

/// <summary>Staging only. The caller must submit detached records through the normal repository batch path.</summary>
internal interface IConditionalBatchStager<T> where T : class, IStoredContract<T>
{
    ValueTask StageAsync(T value, string key, byte[]? metadata, EnvelopeWriteCondition condition);
}
