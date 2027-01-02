// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net.Security;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;

namespace InterfaceDB.Networking.Tcp;

[Flags]
internal enum RepositoryFeatures { None = 0, Search = 1, KeyedReads = 2, ConnectionLogin = 4, CommitCursors = 8, ConcurrentUpdate = 16, CommittedRead = 32 }

/// <summary>
/// Only typed operation connections offer this TLS application protocol. Both peers must
/// negotiate it before exchanging lease controls. Raw sessions use ordinary IDBT frames.
/// </summary>
internal static class RepositoryLeaseProtocol
{
    // Protocol selection is independent of optional features and occurs once per TLS socket.
    private static readonly SslApplicationProtocol Protocol = new("idb-lease/7");
    private static bool Supported => !OperatingSystem.IsAndroid() || OperatingSystem.IsAndroidVersionAtLeast(29);

    internal static List<SslApplicationProtocol>? Offer(bool enabled) => enabled && Supported ? [Protocol] : null;
    internal static bool Negotiated(SslStream stream) => Supported && stream.NegotiatedApplicationProtocol == Protocol;

    // A continuation may attach only the first command of a read-only operation.
    internal static bool CanAttach(EncodedStoreRequest request, RepositoryFeatures features)
        => (features & RepositoryFeatures.ConnectionLogin) != 0 && request switch
        {
            { Command: EncodedStoreCommand.GetMany, Keys: [RepositoryRevisionStore.ClockKey, var key] }
                => (features & RepositoryFeatures.KeyedReads) != 0 && key != RepositoryRevisionStore.ClockKey
                    && ScopedEncodedStore.IsUnpartitioned(key),
            { Command: EncodedStoreCommand.Search, AfterKey: null, Payload: { Length: > 0 and <= TcpSearchProtocol.MaximumBytes } }
                => (features & RepositoryFeatures.Search) != 0,
            _ => false
        };

    internal static bool IsTerminal(EncodedStoreRequest request, EncodedStoreResponse response)
        => request.Command == EncodedStoreCommand.GetMany || request.Command == EncodedStoreCommand.Search
            && response.Found && response.NextAfterKey is null;

    internal static RepositoryFeatures Requested(TcpStoreClientOptions options)
    {
        var requested = options.UseConnectionLogin ? RepositoryFeatures.ConnectionLogin : RepositoryFeatures.None;
        if (options.NegotiateCommittedRead) requested |= RepositoryFeatures.CommittedRead;
        if (options.NegotiateServerSearch) requested |= RepositoryFeatures.Search;
        const EncodedStoreCapabilities pair = EncodedStoreCapabilities.GetMany | EncodedStoreCapabilities.Read;
        if (options.NegotiateKeyedReads && (options.RequiredCapabilities & pair) == pair)
            requested |= RepositoryFeatures.KeyedReads;
        if (options.NegotiateCommitCursors && !options.NegotiateCommittedRead
            && (requested & RepositoryFeatures.KeyedReads) != 0
            && (options.RequiredCapabilities & BatchCommitReceipt.Required) == BatchCommitReceipt.Required)
            requested |= RepositoryFeatures.CommitCursors;
        // A future point needs its own fresh grant. Do not request commit cursors
        // for a snapshot.
        if (options.NegotiateNextInlinePoint && options.UseConnectionLogin
            && (options.RequiredCapabilities & pair) == pair)
            requested |= RepositoryFeatures.KeyedReads;
        return requested;
    }

    internal static WireMessage Release(long id) => new() { Kind = WireMessageKind.ReleaseLease, CorrelationId = id };

    // Zero is a clean release without an invitation to authenticate again.
    internal static WireMessage Released(long id, int idleMilliseconds) => new()
    {
        Kind = WireMessageKind.LeaseReleased, CorrelationId = id, TimeoutMilliseconds = idleMilliseconds
    };

    internal static bool TryReadRelease(WireMessage? reply, long id, out TimeSpan idle)
    {
        idle = default;
        if (reply is not { TimeoutMilliseconds: > 0 and <= 600_000 } ||
            reply != Released(id, reply.TimeoutMilliseconds)) return false;
        idle = TimeSpan.FromMilliseconds(reply.TimeoutMilliseconds);
        return true;
    }
}
