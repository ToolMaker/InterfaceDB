namespace InterfaceDB.Security.Encryption;

public interface IRotatingEncryptor : IEncryptor
{
    EncryptionDecryptionResult DecryptWithMetadata(ReadOnlySpan<byte> cipher);
}

public sealed record EncryptionDecryptionResult(
    byte[] Plaintext,
    string? KeyId,
    bool RequiresReencryption,
    bool UsesCurrentEncryption);
