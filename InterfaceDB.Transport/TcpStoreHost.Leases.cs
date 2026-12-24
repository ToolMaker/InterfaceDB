using System.Net.Security;
using Idb.Authentication;

namespace Idb.Transport;

public sealed partial class TcpStoreHost
{
    // No credential, ClaimsPrincipal, revision reservation, data store or authorization grant
    // survives a lease. These identifiers can only narrow the next independent admission.
    private sealed record LeaseBinding(WireMessageKind Kind, string Alias, EncodedStoreCapabilities Capabilities,
        string? RequestedScope, string? StorageAccessId, string Scope, AccountIdentity Actor)
    {
        internal bool Accepts(WireMessage hello)
        {
            if (hello.StoreAlias != Alias || hello.RequestedScope != RequestedScope
                || hello.StorageAccessId != StorageAccessId || hello.ScopeIdentity != Scope) return false;
            // Discovery has no data capability. Only a fresh typed admission can follow it.
            // The host will check the full manifest and authorize that exact capability set.
            return Kind == WireMessageKind.Discover
                ? hello.Kind is WireMessageKind.Hello or WireMessageKind.RecordHello
                : hello.Kind == Kind && hello.Capabilities == Capabilities;
        }
    }

    // Lives only on the stack of this client's TLS loop, never in a session registry.
    private sealed record ReleasedLease(long Id, LeaseBinding? Binding, DateTimeOffset ExpiresAt, IConnectionLogin? Login,
        TransportLimits Limits, RepositoryFeatures Features);

    private static WireMessage? AttachedRead(SslStream stream, ReleasedLease? previous, WireMessage hello)
    {
        if (hello is not { Kind: WireMessageKind.Hello, TimeoutMilliseconds: > 0, Request: { } read,
                AuthenticationMode: TcpStoreAuthenticationMode.Provider, AccessToken: null }
            || previous is not { Binding: not null, Login: not null } || !RepositoryLeaseProtocol.SupportsInlineReads(stream)
            || !RepositoryLeaseProtocol.CanAttach(read, hello.Features & previous.Features)) return null;
        return new() { Kind = WireMessageKind.Request, CorrelationId = 2, Request = read,
            TimeoutMilliseconds = hello.TimeoutMilliseconds };
    }

    private enum ScopeAdmission { Granted, Waited, Busy }
    private int _waitingInlineReads;
    /// <summary>Current authenticated inline reads waiting for a storage lease across all aliases.</summary>
    public int WaitingInlineReads => Volatile.Read(ref _waitingInlineReads);

    private static void ValidateInlineReadWait(TcpStoreHostOptions options)
    {
        var wait = options.MaximumInlineReadWait;
        if (wait == TimeSpan.Zero) return;
        if (wait < TimeSpan.FromMilliseconds(1) || wait > TimeSpan.FromSeconds(1)
            || wait >= options.HandshakeTimeout || wait >= options.MaximumOperationTimeout)
            throw new ArgumentOutOfRangeException(nameof(options.MaximumInlineReadWait));
        if (!options.AllowConnectionLogin)
            throw new ArgumentException("A read wait requires connection login.", nameof(options.MaximumInlineReadWait));
    }

    // Each waiter already occupies one bounded connection slot. Only a renewed
    // login can attach a read. Other admissions keep their immediate Busy result.
    private async ValueTask<ScopeAdmission> AcquireScopeAsync(RegisteredStore store, string partition,
        WireMessage? attached, CancellationToken token)
    {
        var limit = _options.MaximumInlineReadWait;
        var shared = partition.Length == 0;
        // Preserve immediate admission for all uncontended operations. Partition
        // signals exist only for the lifetime of a held lease on an opted-in host.
        var release = shared || limit == TimeSpan.Zero ? null
            : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (shared ? store.SessionGate.Wait(0) : store.ScopeSessions.TryAdd(partition, release))
            return ScopeAdmission.Granted;
        if (attached is null || limit == TimeSpan.Zero) return ScopeAdmission.Busy;

        var wait = TimeSpan.FromMilliseconds(Math.Min(limit.TotalMilliseconds, attached.TimeoutMilliseconds));
        Interlocked.Increment(ref _waitingInlineReads);
        try
        {
            if (shared)
                return await store.SessionGate.WaitAsync(wait, token).ConfigureAwait(false)
                    ? ScopeAdmission.Waited : ScopeAdmission.Busy;

            // A signal is not a grant. Exactly one caller can claim the next
            // lease. A second race returns Busy without extending the wait.
            if (store.ScopeSessions.TryGetValue(partition, out var prior) && prior is not null)
            {
                try { await prior.Task.WaitAsync(wait, token).ConfigureAwait(false); }
                catch (TimeoutException) { return ScopeAdmission.Busy; }
            }
            token.ThrowIfCancellationRequested();
            return store.ScopeSessions.TryAdd(partition, release) ? ScopeAdmission.Waited : ScopeAdmission.Busy;
        }
        finally { Interlocked.Decrement(ref _waitingInlineReads); }
    }

    private async ValueTask<AuthenticatedIdentity?> RevalidateWaiterAsync(IConnectionLogin login, AccountIdentity actor,
        RegisteredStore store, DataAccessScope scope, WireMessage hello, CancellationToken token)
    {
        try
        {
            var current = await login.RevalidateAsync(token).ConfigureAwait(false);
            if (current?.Principal.Identity?.IsAuthenticated != true || current.GetAccountIdentity() != actor
                || current.ExpiresAt <= _options.TimeProvider.GetUtcNow()) return null;
            var context = new DataAccessContext(current, hello.StoreAlias!, hello.RequestedScope, hello.Capabilities);
            return await RecordAccessValidAsync(store, context, scope, token).ConfigureAwait(false) ? current : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private static bool Requested(WireMessage hello, RepositoryFeatures feature)
        => (hello.Features & feature) != 0;

    private bool AllowKeyedReads(RegisteredStore store, DataAccessContext context, DataAccessScope scope)
    {
        const EncodedStoreCapabilities pair = EncodedStoreCapabilities.Read | EncodedStoreCapabilities.GetMany;
        return store.Registration.Store is not IAccessContextEncodedStore
            && (context.RequiredCapabilities & pair) == pair
            && AllowsRead(store, context, scope, EncodedStoreCapabilities.Read)
            && AllowsRead(store, context, scope, store.Registration.RecordEndpoint is null
                ? EncodedStoreCapabilities.GetMany : pair);
    }

    private bool AllowsRead(RegisteredStore store, DataAccessContext context, DataAccessScope scope,
        EncodedStoreCapabilities required)
    {
        try
        {
            return context.Identity is { } identity
                && ResolveScope(store, context with { RequiredCapabilities = required }) == scope
                && _options.AuthorizeIdentity!(identity, context.StoreAlias, required);
        }
        catch { return false; }
    }

    private async ValueTask<WireMessage?> AwaitNextLeaseAsync(SslStream stream, ReleasedLease release)
    {
        // Leave time for the next active operation. Renewing credentials never resets the
        // physical lifetime. If no idle slot is available the client just closes normally.
        var remaining = release.ExpiresAt - _options.TimeProvider.GetUtcNow() - _options.MaximumOperationTimeout;
        var milliseconds = (int)Math.Clamp(remaining.TotalMilliseconds, 0, _options.IdleTimeout.TotalMilliseconds);
        var reserved = release.Binding is not null && milliseconds > 0 && _idleSlots.Wait(0);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            deadline.CancelAfter(_options.MaximumOperationTimeout);
            await MessagePackFrameCodec.WriteAsync(stream, RepositoryLeaseProtocol.Released(release.Id,
                reserved ? milliseconds : 0), _options.Limits, deadline.Token).ConfigureAwait(false);
            if (!reserved) return null;

            deadline.CancelAfter(milliseconds);
            // On a continuing login, bound any attached read before decoding its fields.
            return release.Login is not null && RepositoryLeaseProtocol.SupportsInlineReads(stream)
                ? await MessagePackFrameCodec.ReadAsync(stream, release.Limits,
                    Math.Min(TransportValidation.MaximumHelloFrameBytes, release.Limits.MaximumFrameBytes), deadline.Token).ConfigureAwait(false)
                : await ReadHelloAsync(stream, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            if (reserved) _idleSlots.Release();
        }
    }
}
