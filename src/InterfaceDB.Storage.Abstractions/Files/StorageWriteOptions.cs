// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage;

/// <summary>Cache routing for physical data writes. Independent of the commit barrier.</summary>
public enum StorageWritePath
{
    Buffered = 0,
    /// <summary>Request direct I/O for eligible ranges. Unsupported files and unaligned edges use buffered I/O.</summary>
    PreferDirect = 1
}

/// <summary>When the provider may publish a successful write to callers.</summary>
public enum WriteAcknowledgement
{
    /// <summary>Retain the provider's existing contract.</summary>
    ProviderDefault = 0,
    /// <summary>Require an explicit durable flush before publishing the commit.</summary>
    AfterFlush = 1,
    /// <summary>Allow a reply after the write completes. Power loss can discard acknowledged writes.</summary>
    AfterWrite = 2
}

/// <summary>Physical file writes. Only an explicit AfterWrite choice relaxes a durable journal.</summary>
public readonly record struct StorageWriteOptions(
    StorageWritePath Path = StorageWritePath.Buffered,
    WriteAcknowledgement Acknowledgement = WriteAcknowledgement.ProviderDefault)
{
    public void Validate(bool requireDurable = false)
    {
        if (!Enum.IsDefined(Path)) throw new ArgumentOutOfRangeException(nameof(Path));
        if (!Enum.IsDefined(Acknowledgement)) throw new ArgumentOutOfRangeException(nameof(Acknowledgement));
        if (requireDurable && Acknowledgement == WriteAcknowledgement.AfterWrite)
            throw new InvalidOperationException("AfterWrite cannot satisfy a durable storage policy.");
    }
}

/// <summary>A successful barrier covers already completed writes on the same open store.
/// A later connection cannot prove that an earlier unconfirmed write survived a restart.</summary>
public interface IStorageCommitBarrier
{
    ValueTask FlushCommitsAsync(CancellationToken cancellationToken = default);
}
