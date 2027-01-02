// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

public sealed partial class TcpStoreHost
{
    // One explicit operation boundary on a negotiated socket. Never installed
    // on the stream itself, so subscriptions and ordinary commands cannot queue.
    internal sealed class PointReplies(TcpStoreHost host) : IDisposable
    {
        private const int MaximumBytes = 16 * 1024;
        private IMemoryOwner<byte>? _admission;
        private DatabaseTelemetryScope _timing;
        private CancellationToken _admissionToken;
        private DateTimeOffset _expiresAt;
        private bool _failed;

        internal int? SentIdleMilliseconds { get; private set; }

        internal void Begin(WireMessage hello, TransportLimits limits, DateTimeOffset expiresAt,
            DatabaseTelemetryScope timing, CancellationToken token)
        {
            if (_admission is not null || SentIdleMilliseconds is not null || _failed)
                throw new InvalidOperationException("The previous point read has not finished.");
            _admission = TransportFrameCodec.RentFrame(hello, limits);
            _timing = timing;
            _expiresAt = expiresAt;
            _admissionToken = token;
        }

        // An asynchronous provider or policy must never hold back admission. Observe
        // the pending check even when the write failed, before retiring its lease.
        internal async ValueTask<bool> WaitForCheckAsync(Stream stream, ValueTask<bool> check)
        {
            try { await FlushAdmissionAsync(stream).ConfigureAwait(false); }
            catch
            {
                try { await check.ConfigureAwait(false); } catch { }
                throw;
            }
            return await check.ConfigureAwait(false);
        }

        internal async ValueTask FlushAdmissionAsync(Stream stream)
        {
            if (_failed) throw new IOException("The read admission could not be delivered.");
            if (_admission is not { } header) return;
            try
            {
                await TransportFrameCodec.WriteFramesAsync(stream, header.Memory, WireMessageKind.HelloResult, 1,
                    _admissionToken).ConfigureAwait(false);
                FinishAdmission();
            }
            catch (Exception ex)
            {
                FailAdmission(ex);
                throw;
            }
        }

        // The complete response is already encoded, validated and independent
        // of the store lease. Reserve the usual idle slot BEFORE promising reuse.
        internal async ValueTask<bool> TrySendAsync(Stream stream, ReadOnlyMemory<byte> body,
            long releaseId, CancellationToken token)
        {
            var header = _admission?.Memory ?? Memory<byte>.Empty;
            if (body.Length > MaximumBytes - 128 - header.Length) return false;
            _admissionToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            int budget = host.IdleBudget(_expiresAt);
            SentIdleMilliseconds = budget > 0 && host._idleSlots.Wait(0) ? budget : 0;
            using var end = TransportFrameCodec.RentFrame(
                RepositoryLeaseProtocol.Released(releaseId, SentIdleMilliseconds.Value), host._options.Limits);
            int length = checked(header.Length + body.Length + end.Memory.Length);
            if (length > MaximumBytes) throw new InvalidOperationException("Unexpected release frame size.");
            byte[] group = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                header.Span.CopyTo(group);
                body.Span.CopyTo(group.AsSpan(header.Length));
                end.Memory.Span.CopyTo(group.AsSpan(header.Length + body.Length));
                await TransportFrameCodec.WriteFramesAsync(stream, group.AsMemory(0, length),
                    header.IsEmpty ? WireMessageKind.Response : WireMessageKind.HelloResult,
                    header.IsEmpty ? 2 : 3, token).ConfigureAwait(false);
                if (!header.IsEmpty) FinishAdmission();
                return true;
            }
            catch (Exception ex)
            {
                FailAdmission(ex);
                throw;
            }
            finally
            {
                group.AsSpan(0, length).Clear();
                ArrayPool<byte>.Shared.Return(group);
            }
        }

        private void FinishAdmission()
        {
            _admission!.Dispose();
            _admission = null;
            _admissionToken = default;
            _timing.Complete();
            _timing = default;
        }

        private void FailAdmission(Exception error)
        {
            _failed = true;
            _admission?.Dispose();
            _admission = null;
            TransportTelemetry.Fail(_timing, error);
            _timing = default;
        }

        internal void EndLease()
        {
            if (SentIdleMilliseconds is > 0) host._idleSlots.Release();
            SentIdleMilliseconds = null;
        }

        public void Dispose()
        {
            EndLease();
            if (_admission is not null)
                FailAdmission(new IOException("The attached read ended before admission was delivered."));
        }
    }
}
