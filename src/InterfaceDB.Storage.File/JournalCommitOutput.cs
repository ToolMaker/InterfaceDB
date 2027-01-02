// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>One commit log, serialized by its existing append gate. Prepared participant
/// data and metadata retain their own ordering barriers even with early acknowledgement.</summary>
internal sealed class JournalCommitOutput : IDisposable
{
    private IDirectFileWriter? _direct;
    private IDurableFileSystem? _files;
    private string? _directory;
    private StorageWriteOptions _options;
    private bool _pending;
    private Exception? _fault;

    internal bool Open(IDurableFileSystem files, string path, SafeFileHandle handle,
        StorageWriteOptions options, bool writeThrough)
    {
        options.Validate();
        _options = writeThrough ? options with { Path = StorageWritePath.Buffered } : options;
        _files = files;
        _directory = Path.GetDirectoryName(path)!;
        if (!writeThrough) Reopen(handle);
        return _direct is not null;
    }

    internal void Reopen(SafeFileHandle handle)
    {
        if (_files is not null && _options.Path == StorageWritePath.PreferDirect)
            _direct = CommitOutput.Open(_files, handle, _directory!, _options);
    }

    internal ValueTask WriteAsync(SafeFileHandle file, ReadOnlyMemory<byte> bytes, long offset, CancellationToken token)
    {
        if (_fault is not null) throw new IOException("Commit log needs recovery.", _fault);
        return CommitOutput.WriteAsync(file, _direct, bytes, offset, token);
    }

    internal void Complete(SafeFileHandle file, IDurableFileSystem files, StorageLog log, bool writeThrough)
    {
        if (_options.Acknowledgement == WriteAcknowledgement.AfterWrite)
        {
            _pending = true;
            return;
        }
        if (writeThrough && _options.Acknowledgement == WriteAcknowledgement.ProviderDefault) return;
        long start = StoragePhaseTrace.Start();
        files.FlushFile(_direct?.Handle ?? file);
        StoragePhaseTrace.Flushed(log, start);
    }

    internal void Flush(SafeFileHandle file)
    {
        if (_fault is not null) throw new IOException("A previous commit barrier failed. Reopen for recovery.", _fault);
        if (!_pending) return;
        try { _files!.FlushFile(_direct?.Handle ?? file); }
        catch (Exception error) { _fault = error; throw; }
        finally { _pending = false; }
    }

    internal void Close(SafeFileHandle file)
    {
        try { if (_pending) Flush(file); }
        finally { Dispose(); file.Dispose(); }
    }

    public void Dispose()
    {
        _direct?.Dispose();
        _direct = null;
    }
}
