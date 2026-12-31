using InterfaceDB.Engine.Storage.Transactions;

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>
/// The common capabilities used by embedded, log-backed repository adapters. File and
/// resident providers can implement individual capabilities without claiming atomic batches.
/// </summary>
public interface IRecordSession<TRecord> : IAsyncDisposable, IRecordReader, IBatchRecordReader<TRecord>,
    IRecordScan<TRecord>, IKeyInventory, IRecordWriter, IAtomicBatchSource<IOwnedRecordBatch>
{
    void ThrowIfUnavailable();
}
