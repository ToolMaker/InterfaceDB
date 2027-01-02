// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;
using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Records;

namespace InterfaceDB.Networking.Tcp.Repositories;

/// <summary>
/// A proof belongs to the exact instance returned to an application, not to a replaceable
/// envelope, a mutable field or an entry in a repository-wide key cache. Keep only the short
/// proof and its identity alive with that instance. No server secret or storage metadata.
/// </summary>
internal static class RecordIdentityBindings<T> where T : class, IStoredContract<T>
{
    private sealed record Issued(TcpRecordReference Identity, byte[] Proof);
    private static readonly ConditionalWeakTable<T, Issued> IssuedTo = new();

    internal static void Attach(T item, TcpRecordReference identity, byte[] payload)
        => IssuedTo.Add(item, new(identity, TcpRecordProtocol.ReadProof(payload)));

    internal static void Publish(T accepted, T caller)
    {
        if (ReferenceEquals(accepted, caller)) return;
        if (!IssuedTo.TryGetValue(accepted, out var issued)) throw Missing();
        IssuedTo.AddOrUpdate(caller, issued);
    }

    internal static void RequireDetached(T item)
    {
        if (IssuedTo.TryGetValue(item, out _)) throw Missing();
    }

    internal static byte[]? ForWrite(T item, string id, long expectedRevision)
    {
        if (!IssuedTo.TryGetValue(item, out var issued))
        {
            if (expectedRevision == 0) return null;
            throw Missing();
        }
        if (issued.Identity.RecordId != id || issued.Identity.Revision != expectedRevision) throw Missing();
        return issued.Proof;
    }

    private static InvalidOperationException Missing()
        => new("This object does not have its original record identity. Reload it before saving or deleting.");
}
