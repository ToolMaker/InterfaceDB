using System.Net.Security;

namespace Idb.Transport;

[Flags]
internal enum RepositoryFeatures { None = 0, Search = 1, KeyedReads = 2, ConnectionLogin = 4, CommitCursors = 8 }

/// <summary>
/// Only typed operation connections offer this TLS application protocol. Both peers must
/// negotiate it before exchanging lease controls. Ordinary IDBT framing stays unchanged.
/// </summary>
internal static class RepositoryLeaseProtocol
{
    private static readonly SslApplicationProtocol Protocol = new("idb-lease/1");
    private static readonly SslApplicationProtocol SearchProtocol = new("idb-lease/2");
    private static readonly SslApplicationProtocol FeatureProtocol = new("idb-lease/3");
    private static readonly SslApplicationProtocol ReadProtocol = new("idb-lease/4");
    private static readonly SslApplicationProtocol CursorProtocol = new("idb-lease/5");

    private static bool Supported => !OperatingSystem.IsAndroid() || OperatingSystem.IsAndroidVersionAtLeast(29);
    internal static List<SslApplicationProtocol>? Offer(bool enabled, bool search = false, bool features = false, bool inlineReads = false,
        bool extended = false)
    {
        if (!Supported || !enabled) return null;
        // v5 permits login across discovery and independently negotiated commit cursors.
        // A legacy peer selects its previous protocol without seeing new feature bits.
        var offers = new List<SslApplicationProtocol>(5);
        if (features && extended) offers.Add(CursorProtocol);
        if (features && inlineReads) offers.Add(ReadProtocol);
        if (features) offers.Add(FeatureProtocol);
        if (search) offers.Add(SearchProtocol);
        offers.Add(Protocol);
        return offers;
    }
    internal static bool SupportsFeatures(SslStream stream)
        => Supported && (stream.NegotiatedApplicationProtocol == FeatureProtocol || SupportsInlineReads(stream));
    internal static bool SupportsInlineReads(SslStream stream)
        => Supported && (stream.NegotiatedApplicationProtocol == ReadProtocol || SupportsExtensions(stream));
    internal static bool SupportsExtensions(SslStream stream)
        => Supported && stream.NegotiatedApplicationProtocol == CursorProtocol;

    // A v4 or later continuation can attach only the first command of a terminal, read-only
    // repository operation. A declined search or a continuation keeps its normal lease.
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

    internal static RepositoryFeatures Requested(SslStream stream, TcpStoreClientOptions options)
    {
        if (!SupportsFeatures(stream)) return RepositoryFeatures.None;
        var requested = options.UseConnectionLogin ? RepositoryFeatures.ConnectionLogin : RepositoryFeatures.None;
        if (options.NegotiateServerSearch) requested |= RepositoryFeatures.Search;
        const EncodedStoreCapabilities pair = EncodedStoreCapabilities.GetMany | EncodedStoreCapabilities.Read;
        if (options.NegotiateKeyedReads && (options.RequiredCapabilities & pair) == pair)
            requested |= RepositoryFeatures.KeyedReads;
        if (options.NegotiateCommitCursors && SupportsExtensions(stream)
            && (requested & RepositoryFeatures.KeyedReads) != 0
            && (options.RequiredCapabilities & BatchCommitReceipt.Required) == BatchCommitReceipt.Required)
            requested |= RepositoryFeatures.CommitCursors;
        return requested;
    }
    internal static bool SupportsSearch(SslStream stream)
        => Supported && stream.NegotiatedApplicationProtocol == SearchProtocol;
    internal static bool Negotiated(SslStream stream)
        => Supported && (stream.NegotiatedApplicationProtocol == Protocol || SupportsSearch(stream) || SupportsFeatures(stream));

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
