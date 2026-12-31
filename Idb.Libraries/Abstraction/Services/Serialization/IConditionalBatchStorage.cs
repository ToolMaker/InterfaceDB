using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>Opt-in providers check all supplied revisions and commit one bounded window atomically.</summary>
internal interface IConditionalBatchStorage
{
    int MaximumConditionalBatchSize { get; }
}

/// <summary>Staging only. The caller must submit detached records through the normal repository batch path.</summary>
internal interface IConditionalBatchStager<T> where T : class, IStoredContract<T>
{
    ValueTask StageAsync(T value, string key, byte[]? metadata, EnvelopeWriteCondition condition);
}
