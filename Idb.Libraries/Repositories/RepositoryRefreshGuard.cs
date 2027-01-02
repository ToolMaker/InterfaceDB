// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Repositories.Synchronization;

public interface IRepositoryRefreshGuard
{
    bool RequiresRefresh(string scope);
    void SetRefreshRequired(string scope, bool required);
}

/// <summary>Keep this directory with one dedicated cache, including during backup and restore.</summary>
public sealed class FileRepositoryRefreshGuard(string directory, IFilePublication? publication = null) : IRepositoryRefreshGuard
{
    private readonly string _directory = Path.GetFullPath(directory);
    private readonly IFilePublication _publication = publication ?? PlatformFilePublication.Instance;

    private string Marker(string scope) => Path.Combine(_directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + ".refresh");

    public bool RequiresRefresh(string scope)
    {
        try { _ = File.GetAttributes(Marker(scope)); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public void SetRefreshRequired(string scope, bool required)
    {
        var path = Marker(scope);
        if (!required) { _publication.Delete(path); return; }
        _publication.EnsureDirectory(_directory);
        var staged = path + ".pending";
        using (var stream = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.WriteByte(1);
            stream.Flush();
            _publication.FlushFile(stream.SafeFileHandle);
        }
        _publication.Replace(staged, path);
    }
}
