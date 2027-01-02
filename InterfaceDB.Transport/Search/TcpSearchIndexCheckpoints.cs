// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text.Json;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>Server-side checkpoint context. A persisted value cannot be moved to a
/// different contract, data set, view, authorized scope, schema or limits profile.</summary>
internal sealed class TcpSearchIndexCheckpoints
{
    private readonly IContextualEncryptor _protection;
    private readonly byte[] _deployment;
    internal TcpSearchIndexPersistence Settings { get; }

    internal bool RestoreOnStartup { get; }

    internal TcpSearchIndexCheckpoints(TcpSearchIndexPersistence settings, TcpStoreRegistration registration, Type contract)
    {
        Settings = settings;
        RestoreOnStartup = IndexStartup.Resolve(settings.SearchIndexStartup, settings.StartupPolicy,
            new(contract, registration.Alias, HasChangeFeed: true)) != IndexStartupStrategy.Rebuild;
        _protection = new AesGcmEncryptor(settings.KeyProvider, new()
        {
            RotationMode = EncryptionRotationMode.ReencryptOnRead
        });
        _deployment = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format = "InterfaceDB/tcp-search-checkpoint/compact-v1",
            settings.DatasetVersion,
            registration.Alias,
            registration.Manifest,
            Storage = registration.RecordEndpoint?.StorageManifest
        }));
    }

    internal sealed record Binding(byte[] Context, string Key, TransportLimits Limits);

    internal Binding Bind(string scope, ReadOnlyMemory<byte> schema, TransportLimits limits)
    {
        var context = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { deployment = _deployment, scope, schema, limits }));
        return new(context, Convert.ToHexString(context), limits);
    }

    internal async ValueTask<EncryptionDecryptionResult?> ReadAsync(Binding binding, CancellationToken token)
    {
        var bytes = await Settings.Store.ReadAsync(binding.Key, token).ConfigureAwait(false);
        if (bytes is null) return null;
        // Bound allocation before opening the frame, including the optional rotation header.
        if (bytes.Length > Settings.MaximumCheckpointBytes + 65536)
            throw new InvalidDataException("Oversized search checkpoint.");
        var decoded = _protection.DecryptWithMetadata(bytes, binding.Context);
        if (decoded.Plaintext.Length <= Settings.MaximumCheckpointBytes) return decoded;
        CryptographicOperations.ZeroMemory(decoded.Plaintext);
        throw new InvalidDataException("Oversized search checkpoint.");
    }

    internal ValueTask WriteAsync(Binding binding, ReadOnlySpan<byte> checkpoint) =>
        Settings.Store.WriteAsync(binding.Key, _protection.Encrypt(checkpoint, binding.Context), CancellationToken.None);

    internal void WriteFailed(Exception _) => Settings.Report(TcpSearchIndexCheckpointEvent.WriteFailed);
}
