using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using InControl.Core.Storage;

namespace InControl.Services.Storage;

/// <summary>
/// At-rest data protector backed by a random 256-bit data encryption key (DEK) wrapped
/// with Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>) and AES-256-GCM
/// authenticated encryption with a fresh 12-byte nonce per write.
/// </summary>
public sealed class DpapiAesGcmDataProtector : IDataProtector, IDisposable
{
    internal const string KeyFileRelativePath = "security/data-key.dpapi";
    private const int DekSizeBytes = 32;
    private static readonly byte[] DpapiEntropy = "InControl.AtRest.DEK.v1"u8.ToArray();

    private readonly IFileStore _fileStore;
    private readonly ILogger<DpapiAesGcmDataProtector> _logger;
    private readonly object _keyLock = new();
    private byte[]? _dek;
    private bool _disposed;

    public DpapiAesGcmDataProtector(IFileStore fileStore, ILogger<DpapiAesGcmDataProtector> logger)
    {
        _fileStore = fileStore ?? throw new ArgumentNullException(nameof(fileStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public bool IsEncryptionActive => OperatingSystem.IsWindows();

    /// <inheritdoc />
    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI at-rest encryption is only supported on Windows.");
        }

        var dek = EnsureKey();
        var output = new byte[DataProtectionEnvelope.HeaderSizeBytes + plaintext.Length];

        var magic = DataProtectionEnvelope.MagicV1;
        magic.CopyTo(output.AsSpan(0, magic.Length));

        var nonce = output.AsSpan(magic.Length, DataProtectionEnvelope.NonceSizeBytes);
        RandomNumberGenerator.Fill(nonce);

        var tag = output.AsSpan(magic.Length + DataProtectionEnvelope.NonceSizeBytes, DataProtectionEnvelope.TagSizeBytes);
        var ciphertext = output.AsSpan(DataProtectionEnvelope.HeaderSizeBytes);

        using var aes = new AesGcm(dek, DataProtectionEnvelope.TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData: magic);

        return output;
    }

    /// <inheritdoc />
    public byte[] Unprotect(ReadOnlySpan<byte> ciphertext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI at-rest encryption is only supported on Windows.");
        }

        if (ciphertext.Length < DataProtectionEnvelope.HeaderSizeBytes
            || !DataProtectionEnvelope.IsProtectedEnvelope(ciphertext))
        {
            throw new CryptographicException("Payload does not contain a valid encrypted envelope header.");
        }

        var dek = EnsureKey();
        var magic = DataProtectionEnvelope.MagicV1;
        var nonce = ciphertext.Slice(magic.Length, DataProtectionEnvelope.NonceSizeBytes);
        var tag = ciphertext.Slice(magic.Length + DataProtectionEnvelope.NonceSizeBytes, DataProtectionEnvelope.TagSizeBytes);
        var encryptedPayload = ciphertext[DataProtectionEnvelope.HeaderSizeBytes..];

        var plaintext = new byte[encryptedPayload.Length];
        using var aes = new AesGcm(dek, DataProtectionEnvelope.TagSizeBytes);
        aes.Decrypt(nonce, encryptedPayload, tag, plaintext, associatedData: magic);

        return plaintext;
    }

    public void Dispose()
    {
        lock (_keyLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_dek is not null)
            {
                CryptographicOperations.ZeroMemory(_dek);
                _dek = null;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private byte[] EnsureKey()
    {
        lock (_keyLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_dek is not null)
                return _dek;

            // Execute file store I/O on the thread pool so synchronous callers on a UI
            // SynchronizationContext cannot deadlock on async file operations.
            _dek = Task.Run(LoadOrCreateKeyAsync).GetAwaiter().GetResult();
            return _dek;
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task<byte[]> LoadOrCreateKeyAsync()
    {
        if (await _fileStore.ExistsAsync(KeyFileRelativePath).ConfigureAwait(false))
        {
            var read = await _fileStore.ReadBytesAsync(KeyFileRelativePath).ConfigureAwait(false);
            if (read.IsFailure)
            {
                throw new CryptographicException($"Failed to read wrapped encryption key: {read.Error.Message}");
            }

            var unwrapped = ProtectedData.Unprotect(read.Value, DpapiEntropy, DataProtectionScope.CurrentUser);
            if (unwrapped.Length != DekSizeBytes)
            {
                CryptographicOperations.ZeroMemory(unwrapped);
                throw new CryptographicException("Unwrapped encryption key has an invalid length.");
            }

            return unwrapped;
        }

        var dek = RandomNumberGenerator.GetBytes(DekSizeBytes);
        var wrapped = ProtectedData.Protect(dek, DpapiEntropy, DataProtectionScope.CurrentUser);
        var write = await _fileStore.WriteBytesAsync(KeyFileRelativePath, wrapped).ConfigureAwait(false);
        if (write.IsFailure)
        {
            CryptographicOperations.ZeroMemory(dek);
            throw new CryptographicException($"Failed to persist wrapped encryption key: {write.Error.Message}");
        }

        _logger.LogInformation("Initialized DPAPI-wrapped AES-256-GCM at-rest encryption key");
        return dek;
    }
}
