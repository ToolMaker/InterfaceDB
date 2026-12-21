using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Storage.Abstractions.Records;

namespace Idb.Libraries.Abstractions.Services.Serialization;

/// <summary>Capabilities used by the managed adapters for log-backed repositories.</summary>
internal interface IEmbeddedStorageSession<TRecord> : IRecordSession<TRecord>
{
    RetainedVersionStatistics RetentionStatistics { get; }
    ValueTask<IRetainedPayloadLease> AcquireRetainedAsync(string key, CancellationToken token);
    ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(CancellationToken token);

    // A definitive rejection can release publication. An uncertain commit must leave it faulted.
    bool IsAdmissionRejection(Exception error);

    // Validate provider-specific journal limits before starting a batch.
    int AdmitPut(int length, string key, int bytes);
}
