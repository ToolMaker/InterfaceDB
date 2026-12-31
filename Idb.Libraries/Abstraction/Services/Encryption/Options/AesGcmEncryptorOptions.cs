namespace InterfaceDB.Security.Encryption;

public sealed class AesGcmEncryptorOptions
{
    /// <summary>Size of the nonce (IV). 12 is the NIST-recommended value for GCM.</summary>
    public int NonceSize { get; init; } = 12;

    /// <summary>Controls whether reads transparently rewrite payloads that use a historical key.</summary>
    public InterfaceDB.Security.Encryption.EncryptionRotationMode RotationMode { get; init; }
        = InterfaceDB.Security.Encryption.EncryptionRotationMode.ReadHistoricalOnly;
}

