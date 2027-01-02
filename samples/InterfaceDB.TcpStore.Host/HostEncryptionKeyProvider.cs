// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Samples.TcpStore.Host;

internal sealed class HostEncryptionKeyProvider : IKeyProvider, IDisposable
{
    private readonly byte[] _key;

    private HostEncryptionKeyProvider(byte[] key) => _key = key;

    internal static HostEncryptionKeyProvider FromEnvironment(string variable, string purpose)
    {
        byte[] key;
        try { key = Convert.FromBase64String(Environment.GetEnvironmentVariable(variable) ?? ""); }
        catch (FormatException) { throw new ArgumentException($"The {purpose} encryption key must be base64."); }
        if (key.Length == 32) return new(key);
        CryptographicOperations.ZeroMemory(key);
        throw new ArgumentException($"A 256-bit {purpose} encryption key is required.");
    }

    public ReadOnlyMemory<byte> GetCurrentKey() => _key;
    public void Dispose() => CryptographicOperations.ZeroMemory(_key);
}
