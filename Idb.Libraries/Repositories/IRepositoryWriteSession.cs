// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Synchronization;

// Internal operation boundary. The borrowed view is valid only inside the callback.
// It is never shared between callers or retained beyond the authenticated lease.
internal interface IRepositoryWriteSession<T> where T : class, IStoredContract<T>
{
    // A projecting peer can normalize editable fields or supply server-only values. A local
    // acknowledgement then needs the accepted object, not just a new delivery stamp.
    bool ReturnsCanonicalValues => false;
    bool SupportsComposition => true;
    IRepositoryWriteSequence<T>? BeginWriteSequence() => null;
    ValueTask<TResult> ExecuteAsync<TResult>(Func<IEnvelopeMetadataRepository<T>, ValueTask<TResult>> operation,
        CancellationToken cancellationToken);
}

// A composition-owned, serial sequence of independent writes. Each callback borrows a
// fresh authorized lease. A null change set requires a complete inventory. Otherwise
// every changed physical key (including removals) is covered since the preceding
// callback's *opening* snapshot. Only point reads are valid for incremental windows.
internal interface IRepositoryWriteSequence<T> where T : class, IStoredContract<T>
{
    ValueTask<TResult> ExecuteAsync<TResult>(
        Func<IEnvelopeMetadataRepository<T>, IReadOnlyCollection<string>?, ValueTask<TResult>> operation,
        CancellationToken cancellationToken);
}
