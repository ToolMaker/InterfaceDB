// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Development.Tests.Tools.Designer;

/// <summary>Each test owns a bounded tree outside the profile. Never follow links when cleaning it.</summary>
internal sealed class DesignerFiles : IDisposable
{
    private readonly string _parent = Path.GetFullPath(OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath());

    public DesignerFiles()
    {
        Root = Path.Combine(_parent, "InterfaceDBDesignerTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Write(string relative, string content)
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        var root = new DirectoryInfo(Root);
        if (!root.Exists) return;
        if (root.Parent?.FullName != Path.TrimEndingDirectorySeparator(_parent) ||
            !root.Name.StartsWith("InterfaceDBDesignerTests-", StringComparison.Ordinal) || root.FullName != Root)
            throw new IOException("Unexpected test folder.");
        RemoveOwned(root);
    }

    private static void RemoveOwned(DirectoryInfo folder)
    {
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected test link.");
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected test link.");
            if (entry is DirectoryInfo child) RemoveOwned(child);
            else entry.Delete();
        }
        folder.Delete();
    }
}
