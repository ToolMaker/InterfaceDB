using System.Security.AccessControl;
using System.Security.Principal;
using Idb.Libraries.Implementation.Maintenance;
using Idb.Libraries.Implementation.Maintenance.Transfers;

namespace InterfaceDb.Tests;

[TestClass]
public sealed class TransferBoundaryTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("idb-transfer-");

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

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

    [TestMethod]
    public async Task LegacyCopyRefusesAnUnownedDestinationDirectory()
    {
        const string version = "1.0.0";
        var source = _root.CreateSubdirectory("source");
        var nested = source.CreateSubdirectory(Path.Combine(version, "data"));
        File.WriteAllText(Path.Combine(nested.FullName, "record"), "input");
        using (var stage = new LegacyWorkspace(Path.Combine(_root.FullName, "output"), null, version))
        {
            var existing = Directory.CreateDirectory(Path.Combine(stage.WorkingPath, "data"));
            File.WriteAllText(Path.Combine(existing.FullName, "unowned"), "keep");
            await Assert.ThrowsAsync<IOException>(() => stage.CopyVersionAsync(source.FullName, 1024, 10, default));
            Assert.IsFalse(File.Exists(Path.Combine(existing.FullName, "record")));
        }
        var retained = Directory.GetFiles(_root.FullName, "unowned", SearchOption.AllDirectories);
        Assert.HasCount(1, retained);
        Assert.AreEqual("keep", File.ReadAllText(retained[0]));
    }

    [TestMethod]
    public async Task RecoveryReplacingAScratchFileCannotTurnSuccessIntoACleanupFailure()
    {
        const string version = "1.0.0";
        var source = _root.CreateSubdirectory("source");
        var data = source.CreateSubdirectory(version);
        var original = Path.Combine(data.FullName, "manifest");
        File.WriteAllText(original, "original");
        using (var stage = new LegacyWorkspace(Path.Combine(_root.FullName, "scratch"), null, version))
        {
            await stage.CopyVersionAsync(source.FullName, 1024, 2, default);
            // A provider can atomically replace metadata while recovering on the private copy.
            var temporary = Path.Combine(stage.WorkingPath, "replacement");
            File.WriteAllText(temporary, "recovered");
            File.Move(temporary, Path.Combine(stage.WorkingPath, "manifest"), overwrite: true);
        }
        Assert.AreEqual("original", File.ReadAllText(original));
        var remaining = Directory.GetFiles(_root.FullName, "manifest", SearchOption.AllDirectories);
        Assert.HasCount(2, remaining);
        Assert.AreEqual("recovered", File.ReadAllText(remaining.Single(path => path != original)));
    }

    [TestMethod]
    public async Task LegacyCopyPreservesNestedAndEmptyRecordsAndCleansAnInterruptedCopy()
    {
        const string version = "1.0.0";
        var source = _root.CreateSubdirectory("source");
        var nested = source.CreateSubdirectory(Path.Combine(version, "data", "child"));
        var bytes = new byte[140_000];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(nested.FullName, "first"), bytes);
        File.WriteAllBytes(Path.Combine(nested.FullName, "empty"), []);
        var target = Path.Combine(_root.FullName, "output");
        using (var stage = new LegacyWorkspace(target, null, version))
        {
            await stage.CopyVersionAsync(source.FullName, bytes.Length, 4, default);
            var directory = Path.Combine(stage.WorkingPath, "data", "child");
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Path.Combine(directory, "first")));
            Assert.AreEqual(0L, new FileInfo(Path.Combine(directory, "empty")).Length);
        }
        using (var partial = new LegacyWorkspace(target, null, version))
            await Assert.ThrowsAsync<InvalidDataException>(() => partial.CopyVersionAsync(source.FullName, 1, 4, default));
        Assert.HasCount(1, _root.GetFileSystemInfos());
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Path.Combine(nested.FullName, "first")));
    }
}
