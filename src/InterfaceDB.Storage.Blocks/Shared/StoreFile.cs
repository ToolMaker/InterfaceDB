using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using Microsoft.Win32.SafeHandles;

namespace InterfaceDB.Engine.Storage.Records;

/// <summary>Exclusive, durably published append file. Engines own their formats and recovery.</summary>
internal sealed class StoreFile : IDisposable
{
    private static readonly FilePublisher Directories = new();
    private readonly FileStream _file;
    private readonly SafeFileHandle? _readHandle;
    private readonly FileStream? _lease;
    private readonly bool _strict;
    private readonly ISegmentWindowReader _reader;
    private readonly IDurableFileSystem _files;

    private StoreFile(FileStream file, FileStream? lease, ISegmentWindowReader reader, IDurableFileSystem files,
        bool strict = false)
    {
        (_file, _lease, _reader, _files, _strict) = (file, lease, reader, files, strict);
        // An independent synchronous Windows handle avoids queuing a positional
        // read behind a durable flush on the writer's handle. Reopen the same
        // file object, never a second pathname. Exclusive offline work needs none.
        if (OperatingSystem.IsWindows() && !strict)
        {
            const uint genericRead = 0x80000000;
            var handle = ReOpenFile(file.SafeFileHandle, genericRead, FileShare.ReadWrite, FileOptions.RandomAccess);
            if (handle.IsInvalid) handle.Dispose();
            else _readHandle = handle;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle source, uint access, FileShare share, FileOptions flags);

    internal static StoreFile Open(string directory, string fileName, string lockName, Func<byte[]>? createHeader,
        IDurableFileSystem files, ISegmentWindowReader reader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        var path = Path.Combine(root, fileName);
        if (createHeader is null)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Compaction requires an existing store.", path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot replace a linked storage file.");
        }
        else Directories.EnsureDirectory(root);
        FileLeaseValidation.RequireExclusiveHandles(root);
        var lease = new FileStream(Path.Combine(root, lockName), FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            if (createHeader is not null && !File.Exists(path))
            {
                var staged = Path.Combine(root, fileName + ".create-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using (var proposal = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        proposal.Write(createHeader());
                        proposal.Flush();
                        files.FlushFile(proposal.SafeFileHandle);
                    }
                    files.PublishFile(staged, path);
                }
                finally { if (File.Exists(staged)) File.Delete(staged); }
            }
            var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.RandomAccess);
            try { return new(file, lease, reader, files, strict: createHeader is null); }
            catch { file.Dispose(); throw; }
        }
        catch { lease.Dispose(); throw; }
    }

    internal long Length => _file.Length;
    internal string PathName => _file.Name;

    // Staging and verification run under the source's exclusive lease. Staging
    // starts with the exact original format header, including the store identity.
    internal StoreFile CreateCandidate(string path, int headerBytes, CancellationToken token)
    {
        var header = new byte[headerBytes];
        ReadExactly(header, 0, token);
        var output = OperatingSystem.IsWindows()
            ? new FileInfo(path).Create(FileMode.CreateNew,
                System.Security.AccessControl.FileSystemRights.Read | System.Security.AccessControl.FileSystemRights.Write,
                FileShare.None, 1, FileOptions.RandomAccess,
                new FileInfo(PathName).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access))
            : new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 1,
                Options = FileOptions.RandomAccess, UnixCreateMode = File.GetUnixFileMode(PathName)
            });
        try
        {
            output.Write(header);
            output.Flush();
            _files.FlushFile(output.SafeFileHandle);
            return new(output, null, _reader, _files, strict: true);
        }
        catch
        {
            output.Dispose();
            File.Delete(path);
            throw;
        }
    }

    internal StoreFile OpenCandidate(string path)
        => new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.RandomAccess),
            null, _reader, _files, strict: true);

    internal void ReplaceWith(string path)
    {
        var destination = PathName;
        _file.Dispose(); // The separate lease remains open through the durable rename.
        try { _files.ReplaceFile(path, destination); }
        catch (Exception error) { throw new IOException("Compaction publication outcome is uncertain. Reopen and verify.", error); }
    }

    internal void ReadExactly(Span<byte> bytes, long offset, CancellationToken token)
    {
        var read = 0;
        while (read < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            var next = _reader.Read(_readHandle ?? _file.SafeFileHandle, bytes[read..], offset + read, token);
            if (next <= 0 || next > bytes.Length - read) throw new InvalidDataException("Unexpected end of storage file.");
            read += next;
        }
    }

    internal void TruncateTail(long end)
    {
        if (_strict) throw new InvalidDataException("Incomplete storage tail. Reopen normally for recovery before compaction.");
        _file.SetLength(end);
        _files.FlushFile(_file.SafeFileHandle);
    }

    // The call boundary is the point of no cancellation. Even a custom filesystem
    // throwing a cancellation/admission exception here has an uncertain outcome.
    internal void WriteAndFlush(ReadOnlySpan<byte> frame, long offset, StorageLog log)
    {
        try
        {
            var start = StoragePhaseTrace.Start();
            RandomAccess.Write(_file.SafeFileHandle, frame, offset);
            StoragePhaseTrace.Written(log, frame.Length, start);
            start = StoragePhaseTrace.Start();
            _files.FlushFile(_file.SafeFileHandle);
            StoragePhaseTrace.Flushed(log, start);
        }
        catch (Exception failure) when (failure is OperationCanceledException or StorageAdmissionException)
        {
            throw new IOException("The submitted write has an uncertain outcome.", failure);
        }
    }

    internal static void Seal(Span<byte> bytes)
        => BinaryPrimitives.WriteUInt32LittleEndian(bytes[^4..], Crc32.HashToUInt32(bytes[..^4]));

    internal static void VerifyChecksum(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[^4..]) != Crc32.HashToUInt32(bytes[..^4]))
            throw new InvalidDataException("Storage checksum mismatch.");
    }

    public void Dispose()
    {
        try { _readHandle?.Dispose(); _file.Dispose(); }
        finally { _lease?.Dispose(); }
    }
}
