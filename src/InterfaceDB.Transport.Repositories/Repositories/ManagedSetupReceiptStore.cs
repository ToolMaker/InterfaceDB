// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Text.Json;
using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Networking.Tcp.Managed;

public interface IManagedSetupReceiptStore
{
    /// <summary>Keyed stores already isolate scopes. A single-file adapter can choose a dedicated location.</summary>
    IManagedSetupReceiptStore ForAccount(string scope) => this;
    ValueTask<string?> ReadAsync(string scope, CancellationToken cancellationToken = default);
    ValueTask WriteAsync(string scope, string signedReceipt, CancellationToken cancellationToken = default);
}

/// <summary>Bounded, atomically replaced approval receipt. Integrity comes from the server signature, not this file.</summary>
public sealed class FileManagedSetupReceiptStore : IManagedSetupReceiptStore
{
    private readonly string _path;
    private readonly IFilePublication _publication;

    public FileManagedSetupReceiptStore(string path) : this(path, PlatformFilePublication.Instance) { }

    public FileManagedSetupReceiptStore(string path, IFilePublication publication)
    {
        _path = Path.GetFullPath(path);
        _publication = publication ?? throw new ArgumentNullException(nameof(publication));
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed record State(string Scope, string Receipt);
    public IManagedSetupReceiptStore ForAccount(string scope) => new FileManagedSetupReceiptStore(
        Path.Combine(_path + ".accounts", ManagedSetupProtocol.Hash(scope) + ".json"), _publication);

    public async ValueTask<string?> ReadAsync(string scope, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return null;
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > ManagedSetupProtocol.MaximumReceiptBytes * 3) throw new InvalidDataException("Invalid setup receipt size.");
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize<State>(bytes) ?? throw new InvalidDataException("Invalid setup receipt.");
            if (state.Scope is null || state.Scope.Length > 128 || state.Receipt is null || state.Receipt.Length > ManagedSetupProtocol.MaximumReceiptBytes * 2)
                throw new InvalidDataException("Invalid setup receipt.");
            return state.Scope == scope ? state.Receipt : null;
        }
        finally { _gate.Release(); }
    }
    public async ValueTask WriteAsync(string scope, string signedReceipt, CancellationToken cancellationToken = default)
    {
        if (scope.Length > 128 || signedReceipt.Length > ManagedSetupProtocol.MaximumReceiptBytes * 2) throw new ArgumentException("Invalid setup receipt size.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            _publication.EnsureDirectory(Path.GetDirectoryName(_path)!);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new State(scope, signedReceipt)), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                _publication.FlushFile(stream.SafeFileHandle);
            }
            _publication.Replace(temporary, _path);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { _gate.Release(); }
        }
    }
}
