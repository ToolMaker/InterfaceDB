namespace Idb.Libraries.Abstractions.Services.Encryption.Options;

public sealed class AesGcmEncryptorOptions
{
    /// <summary>Size of the nonce (IV). 12 is the NIST-recommended value for GCM.</summary>
    public int NonceSize { get; init; } = 12;

    /// <summary>Controls whether reads transparently rewrite payloads that use a historical key.</summary>
    public Idb.Libraries.Abstractions.Enums.EncryptionRotationMode RotationMode { get; init; }
        = Idb.Libraries.Abstractions.Enums.EncryptionRotationMode.ReadHistoricalOnly;
}

