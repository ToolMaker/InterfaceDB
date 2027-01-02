// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Security.Encryption;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InterfaceDB.Development.Tests;

/// <summary>
/// Tests that exercise repository behaviour keep their independent witness across
/// repository reopens. File identity and locking tests require the native witness.
/// </summary>
internal static class RepositoryTestWitness
{
    internal static bool HasNativeFiles => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    internal static void RequireNativeFiles()
    {
        if (!HasNativeFiles)
            Assert.Inconclusive("This test needs the Windows or Linux file rollback witness.");
    }

    internal static IRecordRollbackAnchor Create(string path) =>
        HasNativeFiles ? FileRecordRollbackAnchor.Create(path) : new InProcessWitness();

    internal static IRecordRollbackAnchor Reopen(string path, IRecordRollbackAnchor existing) =>
        HasNativeFiles ? FileRecordRollbackAnchor.Open(path) : existing;

    // One isolated test only. There is no persistence beyond this process.
    private sealed class InProcessWitness : IRecordRollbackAnchor
    {
        private readonly Dictionary<string, string> _heads = new(StringComparer.Ordinal);

        public void Verify(RecordFingerprint current)
        {
            lock (_heads) Check(current);
        }

        private void Check(RecordFingerprint current)
        {
            if (_heads.GetValueOrDefault(current.ContextDigest) != current.PayloadDigest)
                throw new RecordRollbackException();
        }

        public void Commit(IReadOnlyList<RecordFingerprintChange> changes)
        {
            // Check the entire batch before publishing any change. O(batch) expected
            // time and O(1) scratch, with one retained digest per live key.
            lock (_heads)
            {
                foreach (var change in changes) Check(change.Previous);
                foreach (var change in changes)
                {
                    if (change.NewPayloadDigest is { } next)
                        _heads[change.Previous.ContextDigest] = next;
                    else
                        _heads.Remove(change.Previous.ContextDigest);
                }
            }
        }
    }
}
