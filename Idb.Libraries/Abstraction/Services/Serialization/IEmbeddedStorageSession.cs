// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Revisions;

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>Capabilities used by the managed adapters for log-backed repositories.</summary>
internal interface IEmbeddedSessionState : IRecordReader, IKeyInventory
{
    RetainedVersionStatistics RetentionStatistics { get; }
    ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(CancellationToken token);
}

/// <summary>Only sessions that support historical edits should offer retained leases.</summary>
internal interface IRetainedPayloadSource
{
    ValueTask<IRetainedPayloadLease> AcquireRetainedAsync(string key, CancellationToken token);
}

/// <summary>Common admission and batch sizing, independent of log format and retention.</summary>
internal interface IEmbeddedStorageSession<TRecord> : IRecordSession<TRecord>
{
    // A definitive rejection can release publication. An uncertain commit must leave it faulted.
    bool IsAdmissionRejection(Exception error);

    // Validate provider-specific journal limits before starting a batch.
    int AdmitPut(int length, string key, int bytes);
}
