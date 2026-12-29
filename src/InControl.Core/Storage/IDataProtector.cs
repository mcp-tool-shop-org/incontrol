namespace InControl.Core.Storage;

/// <summary>
/// Protects persisted application data at rest.
/// </summary>
public interface IDataProtector
{
    /// <summary>
    /// True when this protector actively encrypts payloads at rest.
    /// </summary>
    bool IsEncryptionActive { get; }

    /// <summary>
    /// Encrypts plaintext bytes into a protected envelope.
    /// </summary>
    byte[] Protect(ReadOnlySpan<byte> plaintext);

    /// <summary>
    /// Decrypts and authenticates a protected envelope back to plaintext bytes.
    /// </summary>
    byte[] Unprotect(ReadOnlySpan<byte> ciphertext);
}

/// <summary>
/// Pass-through data protector used when at-rest encryption is not active.
/// </summary>
public sealed class NoOpDataProtector : IDataProtector
{
    /// <summary>
    /// Shared singleton instance.
    /// </summary>
    public static NoOpDataProtector Instance { get; } = new();

    private NoOpDataProtector()
    {
    }

    /// <inheritdoc />
    public bool IsEncryptionActive => false;

    /// <inheritdoc />
    public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();

    /// <inheritdoc />
    public byte[] Unprotect(ReadOnlySpan<byte> ciphertext) => ciphertext.ToArray();
}

/// <summary>
/// Versioned binary envelope metadata for at-rest encrypted storage files.
/// The magic prefix is invalid UTF-8 JSON so encrypted files are unambiguously
/// distinguished from legacy plaintext JSON files.
/// </summary>
public static class DataProtectionEnvelope
{
    /// <summary>
    /// 8-byte version 1 envelope magic header ("ICENC\0\x01\0").
    /// </summary>
    public static ReadOnlySpan<byte> MagicV1 => [0x49, 0x43, 0x45, 0x4E, 0x43, 0x00, 0x01, 0x00];

    /// <summary>
    /// AES-GCM nonce length in bytes (96-bit standard nonce).
    /// </summary>
    public const int NonceSizeBytes = 12;

    /// <summary>
    /// AES-GCM authentication tag length in bytes (128-bit tag).
    /// </summary>
    public const int TagSizeBytes = 16;

    /// <summary>
    /// Total fixed header overhead in bytes (magic + nonce + tag).
    /// </summary>
    public const int HeaderSizeBytes = 8 + NonceSizeBytes + TagSizeBytes;

    /// <summary>
    /// Returns true when the payload begins with the versioned InControl encrypted envelope magic.
    /// </summary>
    public static bool IsProtectedEnvelope(ReadOnlySpan<byte> data) =>
        data.Length >= MagicV1.Length && data[..MagicV1.Length].SequenceEqual(MagicV1);
}
