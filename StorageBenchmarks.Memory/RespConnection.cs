// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace InterfaceDB.Development.Benchmarks.Memory;

// A single binary-safe RESP2 codec on both sides of the cache experiment. Each worker
// owns one TLS connection. There is no pipelining, retry or implicit client cache.
internal sealed class Reply(byte kind, byte[]? body = null, Reply[]? children = null)
{
    internal byte Kind => kind;
    internal byte[] Bytes => body ?? throw new InvalidDataException("Expected data.");
    internal string Text => Encoding.UTF8.GetString(Bytes);
    internal bool Missing => body is null && kind == '$';
    internal Reply[] Items => children ?? throw new InvalidDataException("Expected an array.");
    internal static Reply Bulk(byte[]? data) => new((byte)'$', data);
    internal static Reply List(Reply[] parts) => new((byte)'*', children: parts);
    internal static Reply Integer(long number) => new((byte)':', Encoding.ASCII.GetBytes(number.ToString(CultureInfo.InvariantCulture)));
    internal static Reply Status(string status) => new((byte)'+', Encoding.ASCII.GetBytes(status));
    internal static readonly Reply Ok = Status("OK");
    internal static readonly Reply Denied = new((byte)'-', "NOAUTH"u8.ToArray());
    internal void Expect(string value)
    {
        if (Text != value) throw new InvalidDataException($"Expected {value}.");
    }

    internal void Write(ArrayBufferWriter<byte> writer)
    {
        writer.GetSpan(1)[0] = Kind;
        writer.Advance(1);
        if (kind == '*')
        {
            WriteNumber(writer, Items.Length);
            foreach (var item in Items) item.Write(writer);
        }
        else
        {
            if (kind == '$') WriteNumber(writer, body?.Length ?? -1);
            if (body is null) return;
            writer.Write(body);
            writer.Write("\r\n"u8);
        }
    }

    private static void WriteNumber(ArrayBufferWriter<byte> writer, int value)
    {
        if (!Utf8Formatter.TryFormat(value, writer.GetSpan(12), out int n)) throw new InvalidDataException();
        writer.Advance(n);
        writer.Write("\r\n"u8);
    }
}

internal sealed class RespConnection(TcpClient tcp, SslStream tls) : IAsyncDisposable
{
    private readonly byte[] _input = new byte[32768];
    private readonly ArrayBufferWriter<byte> _output = new(4096);
    private int _offset, _available, _remaining, _parts;

    internal static async Task<RespConnection> Connect(X509Certificate2 certificate, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, 6379, token);
            var stream = new SslStream(client.GetStream(), false, (_, peer, _, errors) =>
                peer is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0
                && peer.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, token);
            return new RespConnection(client, stream);
        }
        catch { client.Dispose(); throw; }
    }

    internal ValueTask<Reply> Call(params string[] words) =>
        Call(Array.ConvertAll(words, Encoding.UTF8.GetBytes));

    internal async ValueTask<Reply> Call(byte[][] parts)
    {
        await Send(Reply.List(Array.ConvertAll(parts, Reply.Bulk)));
        var reply = await Receive() ?? throw new EndOfStreamException();
        if (reply.Kind == '-')
        {
            // Never log echoed arguments (AUTH in particular).
            string reason = reply.Text.Split(' ', 2)[0];
            throw new InvalidDataException($"Command {Encoding.ASCII.GetString(parts[0])} failed ({reason}).");
        }
        return reply;
    }

    internal async ValueTask Send(Reply reply)
    {
        _output.Clear();
        reply.Write(_output);
        await tls.WriteAsync(_output.WrittenMemory);
    }

    private async ValueTask<bool> Fill()
    {
        if (_offset < _available) return true;
        _offset = 0;
        _available = await tls.ReadAsync(_input);
        return _available > 0;
    }

    internal async ValueTask<Reply?> Receive()
    {
        if (!await Fill()) return null;
        _remaining = 4 * 1024 * 1024;
        _parts = 32768;
        return await ReadPart(0);
    }

    private async ValueTask<byte> Next()
    {
        if (!await Fill()) throw new EndOfStreamException();
        return _input[_offset++];
    }

    private readonly byte[] _line = new byte[2048];
    private async ValueTask<Reply> ReadPart(int depth)
    {
        if (depth > 5 || --_parts < 0) throw new InvalidDataException("Frame exceeds fixture limits.");
        var kind = await Next();
        int length = 0;
        for (;;)
        {
            byte value = await Next();
            if (value == '\r') break;
            if (length == _line.Length) throw new InvalidDataException("Oversized header.");
            _line[length++] = value;
        }
        if (await Next() != '\n' || (_remaining -= length + 3) < 0) throw new InvalidDataException("Invalid header.");
        if (kind is (byte)'+' or (byte)'-' or (byte)':') return new(kind, _line[..length]);
        if (!Utf8Parser.TryParse(_line.AsSpan(0, length), out int size, out int used) || used != length)
            throw new InvalidDataException("Invalid size.");
        if (kind == '*')
        {
            if (size < 0 || size > _parts) throw new InvalidDataException("Invalid array.");
            var items = new Reply[size];
            for (int i = 0; i < size; i++) items[i] = await ReadPart(depth + 1);
            return Reply.List(items);
        }
        if (kind != '$' || size < -1 || size > _remaining) throw new InvalidDataException("Invalid string.");
        if (size == -1) return Reply.Bulk(null);
        _remaining -= size;
        byte[] payload = new byte[size];
        for (int i = 0; i < size;)
        {
            if (!await Fill()) throw new EndOfStreamException();
            int take = Math.Min(_available - _offset, size - i);
            _input.AsSpan(_offset, take).CopyTo(payload.AsSpan(i));
            _offset += take;
            i += take;
        }
        if (await Next() != '\r' || await Next() != '\n') throw new InvalidDataException("Invalid string termination.");
        return Reply.Bulk(payload);
    }

    public async ValueTask DisposeAsync()
    {
        try { await tls.DisposeAsync(); }
        finally { tcp.Dispose(); }
    }
}
