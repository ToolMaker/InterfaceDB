// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.AccessControl;
using System.Security.Principal;
using InterfaceDB.Engine.Storage.Files.Transfers;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class TransferBoundaryTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("idb-transfer-");

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    [TestMethod]
    public void UnixPublicationKeepsTheStoreAndFilesPrivateToTheOwner()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Unix transfer modes only.");
            return;
        }

        var destination = Path.Combine(_root.FullName, "published");
        using (var stage = TransferTree.Stage(destination, "restore"))
        {
            using (var output = stage.CreateFile("record", writeThrough: true)) output.WriteByte(1);
            stage.Publish(_ => { }, default);
        }

        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.AreEqual(owner | UnixFileMode.UserExecute, File.GetUnixFileMode(destination));
        var file = Path.Combine(destination, "record");
        Assert.AreEqual(owner, File.GetUnixFileMode(file));
        CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(file));
    }

    [TestMethod]
    public void WindowsPublicationKeepsTheStagingPermissionsOnTheStoreAndItsFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows access control only.");
            return;
        }
        var destination = Path.Combine(_root.FullName, "published");
        using (var stage = TransferTree.Stage(destination, "restore"))
        {
            using (var output = stage.CreateFile("record")) output.WriteByte(1);
            stage.Publish(_ => { }, default);
        }

        using var creator = WindowsIdentity.GetCurrent();
        var expected = new HashSet<string> { creator.User!.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value };
        var folder = new DirectoryInfo(destination).GetAccessControl();
        var record = new FileInfo(Path.Combine(destination, "record")).GetAccessControl();
        foreach (var acl in new FileSystemSecurity[] { folder, record })
        {
            var allowed = new HashSet<string>();
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                allowed.Add(rule.IdentityReference.Value);
                Assert.IsTrue(rule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
            }
            Assert.IsTrue(expected.SetEquals(allowed));
        }
    }
}
