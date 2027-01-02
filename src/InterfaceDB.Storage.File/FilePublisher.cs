// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.ComponentModel;
using InterfaceDB.Engine.Storage.Files.Contracts;

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>OS publication barriers; durability still depends on the filesystem and device honouring flushes.</summary>
public sealed class FilePublisher
{
    private readonly IDurableFileSystem _files;

    public FilePublisher() : this(DurableFileSystem.Instance) { }
    public FilePublisher(IDurableFileSystem files) => _files = files ?? throw new ArgumentNullException(nameof(files));

    public void EnsureDirectory(string directoryPath) => EnsureDirectory(_files, directoryPath);

    internal static void EnsureDirectory(IDurableFileSystem files, string directoryPath)
    {
        var directory = Path.GetFullPath(directoryPath);
        if (!OperatingSystem.IsWindows())
        {
            FilePublicationDirectories.EnsureDirectory(files, directory, static (owner, path) => owner.FlushDirectory(path));
            return;
        }

        if (Directory.Exists(directory)) return;
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory))
            ?? throw new IOException("The storage volume must already exist.");
        EnsureDirectory(files, parent);
        var staged = Path.Combine(parent, ".idb-directory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staged);
        try
        {
            // Windows has no generally usable directory fsync. Publish each newly
            // created directory with the same write-through rename used for payloads.
            MoveWindows(staged, directory, replace: false);
        }
        catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 80 or 183 }
                                      && Directory.Exists(directory))
        {
            // Another creator won the destination; the owned staging directory stays empty.
        }
        finally
        {
            if (Directory.Exists(staged)) Directory.Delete(staged); // Owned, empty staging directory only.
        }
    }

    public void Replace(string stagedPath, string destinationPath)
    {
        var started = StoragePhaseTrace.Start();
        _files.ReplaceFile(stagedPath, destinationPath);
        StoragePhaseTrace.Flushed(StorageLog.FileProposal, started, StorageBarrier.Publication);
    }

    public void Delete(string path)
    {
        if (!File.Exists(path)) return;
        var started = StoragePhaseTrace.Start();
        if (OperatingSystem.IsWindows())
        {
            // Publish disappearance with a write-through rename. A crash can leave only an
            // ignored tombstone, never a live payload whose deletion was acknowledged.
            var tombstone = path + ".idb-deleted-" + Guid.NewGuid().ToString("N");
            _files.PublishFile(path, tombstone);
            File.Delete(tombstone);
        }
        else
        {
            File.Delete(path);
            FlushDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        }
        StoragePhaseTrace.Flushed(StorageLog.FileProposal, started, StorageBarrier.Publication);
    }

    public void FlushDirectory(string directoryPath)
    {
        if (OperatingSystem.IsWindows()) return; // Publication uses MOVEFILE_WRITE_THROUGH.
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() || OperatingSystem.IsFreeBSD()
              || DurableFileSystem.IsApple))
            throw new PlatformNotSupportedException("Durable directory publication is unsupported on this platform.");
        var started = StoragePhaseTrace.Start();
        _files.FlushDirectory(directoryPath);
        StoragePhaseTrace.Flushed(StorageLog.FileProposal, started, StorageBarrier.Directory);
    }

    private static void MoveWindows(string source, string destination, bool replace)
    {
        var error = WindowsFilePublication.Move(source, destination, replace, Thread.Sleep);
        if (error != 0)
            throw new IOException("Unable to publish file durably.", new Win32Exception(error));
    }
}
