// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Net.Security;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp;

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

    private static WireMessage? AttachedRead(ReleasedLease? previous, WireMessage hello)
    {
        if (hello is not { Kind: WireMessageKind.Hello, TimeoutMilliseconds: > 0, Request: { } read,
                AuthenticationMode: TcpStoreAuthenticationMode.Provider, AccessToken: null }
            || previous is not { Binding: not null, Login: not null }
            || !RepositoryLeaseProtocol.CanAttach(read, hello.Features & previous.Features)) return null;
        return new() { Kind = WireMessageKind.Request, CorrelationId = 2, Request = read,
            TimeoutMilliseconds = hello.TimeoutMilliseconds };
    }

    private enum ScopeAdmission { Granted, Waited, Busy }
    private int _waitingInlineReads;
    private int _waitingRepositoryLeases;
    /// <summary>Current authenticated inline reads waiting for a storage lease across all aliases.</summary>
    public int WaitingInlineReads => Volatile.Read(ref _waitingInlineReads);
    /// <summary>Current authenticated renewals waiting without an attached command.</summary>
    public int WaitingRepositoryLeases => Volatile.Read(ref _waitingRepositoryLeases);

    private static void ValidateAdmissionWait(TcpStoreHostOptions options, TimeSpan wait, string setting)
    {
        if (wait == TimeSpan.Zero) return;
        if (wait < TimeSpan.FromMilliseconds(1) || wait > TimeSpan.FromSeconds(1)
            || wait >= options.HandshakeTimeout || wait >= options.MaximumOperationTimeout)
            throw new ArgumentOutOfRangeException(setting);
        if (!options.AllowConnectionLogin)
            throw new ArgumentException("A lease wait requires connection login.", setting);
    }

    // Each waiter already occupies one bounded connection slot. A non-inline
    // renewal carries no command. Only an already bound login can wait.
    private async ValueTask<ScopeAdmission> AcquireScopeAsync(RegisteredStore store, string partition,
        WireMessage? attached, bool renewed, CancellationToken token)
    {
        var limit = attached is not null ? _options.MaximumInlineReadWait
            : renewed ? _options.MaximumRepositoryLeaseWait : TimeSpan.Zero;
        var shared = partition.Length == 0;
        // Preserve immediate admission for all uncontended operations. Partition
        // signals exist only for the lifetime of a held lease on an opted-in host.
        var release = shared || (_options.MaximumInlineReadWait == TimeSpan.Zero
            && _options.MaximumRepositoryLeaseWait == TimeSpan.Zero) ? null
            : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (shared ? store.SessionGate.Wait(0) : store.ScopeSessions.TryAdd(partition, release))
            return ScopeAdmission.Granted;
        if (limit == TimeSpan.Zero) return ScopeAdmission.Busy;

        var wait = attached is null ? limit
            : TimeSpan.FromMilliseconds(Math.Min(limit.TotalMilliseconds, attached.TimeoutMilliseconds));
        if (attached is null) Interlocked.Increment(ref _waitingRepositoryLeases);
        else Interlocked.Increment(ref _waitingInlineReads);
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
        finally
        {
            if (attached is null) Interlocked.Decrement(ref _waitingRepositoryLeases);
            else Interlocked.Decrement(ref _waitingInlineReads);
        }
    }

    private async ValueTask<(ScopeAdmission, SharedScopeScheduler.Lease?)> AcquireScheduledAsync(
        SharedScopeScheduler scheduler, WireMessage? attached, bool renewed, string? updateKey,
        bool readOnlySearch, CancellationToken token)
    {
        var limit = attached is not null ? _options.MaximumInlineReadWait
            : renewed ? _options.MaximumRepositoryLeaseWait : TimeSpan.Zero;
        var lease = scheduler.Enter(updateKey, attached?.Request?.Command,
            limit > TimeSpan.Zero, out var waited, readOnlySearch);
        if (!waited) return (ScopeAdmission.Granted, lease);
        if (limit == TimeSpan.Zero) return (ScopeAdmission.Busy, null);
        if (attached is null) Interlocked.Increment(ref _waitingRepositoryLeases);
        else Interlocked.Increment(ref _waitingInlineReads);
        try
        {
            var wait = attached is null ? limit
                : TimeSpan.FromMilliseconds(Math.Min(limit.TotalMilliseconds, attached.TimeoutMilliseconds));
            await lease.Granted.Task.WaitAsync(wait, token).ConfigureAwait(false);
            return (ScopeAdmission.Waited, lease);
        }
        catch (TimeoutException)
        {
            lease.Dispose();
            return (ScopeAdmission.Busy, null);
        }
        catch
        {
            // A grant can race cancellation. Dispose removes a pending request
            // or releases a granted lease without leaving a round blocked.
            lease.Dispose();
            throw;
        }
        finally
        {
            if (attached is null) Interlocked.Decrement(ref _waitingRepositoryLeases);
            else Interlocked.Decrement(ref _waitingInlineReads);
        }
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

    private int IdleBudget(DateTimeOffset expiresAt)
    {
        // Reuse cannot extend the physical lifetime or consume the next operation budget.
        var remaining = expiresAt - _options.TimeProvider.GetUtcNow() - _options.MaximumOperationTimeout;
        return (int)Math.Clamp(remaining.TotalMilliseconds, 0, _options.IdleTimeout.TotalMilliseconds);
    }

    private async ValueTask<WireMessage?> AwaitNextLeaseAsync(SslStream stream, ReleasedLease release, PointReplies? point)
    {
        var sent = point?.SentIdleMilliseconds;
        var milliseconds = sent ?? IdleBudget(release.ExpiresAt);
        var reserved = sent.HasValue ? milliseconds > 0
            : release.Binding is not null && milliseconds > 0 && _idleSlots.Wait(0);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            if (!sent.HasValue)
            {
                deadline.CancelAfter(_options.MaximumOperationTimeout);
                await TransportFrameCodec.WriteAsync(stream, RepositoryLeaseProtocol.Released(release.Id,
                    reserved ? milliseconds : 0), _options.Limits, deadline.Token).ConfigureAwait(false);
            }
            if (!reserved) return null;

            deadline.CancelAfter(milliseconds);
            // On a continuing login, bound any attached read before decoding its fields.
            return release.Login is not null
                ? await TransportFrameCodec.ReadAsync(stream, release.Limits,
                    Math.Min(TransportValidation.MaximumHelloFrameBytes, release.Limits.MaximumFrameBytes), deadline.Token).ConfigureAwait(false)
                : await ReadHelloAsync(stream, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            if (sent.HasValue) point!.EndLease();
            else if (reserved) _idleSlots.Release();
        }
    }
}
