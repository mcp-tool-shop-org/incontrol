using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using InControl.Core.Assistant;
using InControl.Core.Models;
using InControl.Core.Storage;
using InControl.Services.Storage;
using Xunit;

namespace InControl.Services.Tests.Storage;

public class DataProtectionStorageTests : IDisposable
{
    private readonly string _root;
    private readonly FileStore _files;

    public DataProtectionStorageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"InControlCryptoTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _files = new FileStore(NullLogger<FileStore>.Instance, _root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void DpapiAesGcmDataProtector_RoundTripsWithUniqueNoncesAndPersistedWrappedKey()
    {
        var plaintext = Encoding.UTF8.GetBytes("{\"secret\":\"harbour-key-42\"}");

        if (!OperatingSystem.IsWindows())
        {
            using var nonWindows = new DpapiAesGcmDataProtector(_files, NullLogger<DpapiAesGcmDataProtector>.Instance);
            nonWindows.IsEncryptionActive.Should().BeFalse();
            var protectAct = () => nonWindows.Protect(plaintext);
            var unprotectAct = () => nonWindows.Unprotect(plaintext);
            protectAct.Should().Throw<PlatformNotSupportedException>();
            unprotectAct.Should().Throw<PlatformNotSupportedException>();
            return;
        }

        byte[] cipher1;
        byte[] cipher2;

        using (var first = new DpapiAesGcmDataProtector(_files, NullLogger<DpapiAesGcmDataProtector>.Instance))
        {
            first.IsEncryptionActive.Should().BeTrue();
            cipher1 = first.Protect(plaintext);
            cipher2 = first.Protect(plaintext);

            DataProtectionEnvelope.IsProtectedEnvelope(cipher1).Should().BeTrue();
            cipher1.Should().NotEqual(cipher2, "each write must use a fresh random 12-byte nonce");
            Encoding.UTF8.GetString(cipher1).Should().NotContain("harbour-key-42");
            first.Unprotect(cipher1).Should().Equal(plaintext);
        }

        // Wrapped key file is persisted and reloads cleanly in a new protector instance.
        File.Exists(_files.GetFullPath(DpapiAesGcmDataProtector.KeyFileRelativePath)).Should().BeTrue();
        using var second = new DpapiAesGcmDataProtector(_files, NullLogger<DpapiAesGcmDataProtector>.Instance);
        second.Unprotect(cipher1).Should().Equal(plaintext);
        second.Unprotect(cipher2).Should().Equal(plaintext);
    }

    [Fact]
    public void DpapiAesGcmDataProtector_OneByteTamper_ThrowsCryptographicException()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var protector = new DpapiAesGcmDataProtector(_files, NullLogger<DpapiAesGcmDataProtector>.Instance);
        var protectedBytes = protector.Protect("sensitive payload"u8);

        // Tamper ciphertext byte
        var tamperedCipher = protectedBytes.ToArray();
        tamperedCipher[^1] ^= 0x01;
        var actCipher = () => protector.Unprotect(tamperedCipher);
        actCipher.Should().Throw<CryptographicException>();

        // Tamper tag byte
        var tamperedTag = protectedBytes.ToArray();
        tamperedTag[DataProtectionEnvelope.MagicV1.Length + DataProtectionEnvelope.NonceSizeBytes] ^= 0x80;
        var actTag = () => protector.Unprotect(tamperedTag);
        actTag.Should().Throw<CryptographicException>();

        // Tamper header magic byte
        var tamperedMagic = protectedBytes.ToArray();
        tamperedMagic[0] ^= 0xFF;
        var actMagic = () => protector.Unprotect(tamperedMagic);
        actMagic.Should().Throw<CryptographicException>();
    }

    [Fact]
    public async Task JsonSessionMemory_EncryptsAtRest_MigratesLegacyPlaintext_AndFailsSafelyOnTamper()
    {
        var projectId = ChatProject.GeneralId;
        var protector = CreatePlatformProtector(out var disposableProtector);
        using var _ = disposableProtector;

        // 1. Write a legacy plaintext memories.json using NoOpDataProtector.
        using (var legacy = new JsonSessionMemory(_files, NullLogger<JsonSessionMemory>.Instance))
        {
            await legacy.RememberAsync(AssistantMemoryItem.Create(
                MemoryType.Fact, MemoryScope.User, MemorySource.ExplicitUser,
                "legacy-key", "legacy-plaintext-secret", projectId: projectId));
        }

        var memPath = _files.GetFullPath("memories.json");
        (await File.ReadAllTextAsync(memPath)).Should().Contain("legacy-plaintext-secret");

        // 2. Open with encrypted protector -> transparently loads legacy plaintext and encrypts on next save.
        using (var encrypted = new JsonSessionMemory(_files, NullLogger<JsonSessionMemory>.Instance, protector))
        {
            var items = await encrypted.ListAsync(projectId, null);
            items.Should().ContainSingle(i => i.Value == "legacy-plaintext-secret");

            await encrypted.RememberAsync(AssistantMemoryItem.Create(
                MemoryType.Fact, MemoryScope.User, MemorySource.ExplicitUser,
                "encrypted-key", "top-secret-note", projectId: projectId));
        }

        var rawBytes = await File.ReadAllBytesAsync(memPath);
        DataProtectionEnvelope.IsProtectedEnvelope(rawBytes).Should().BeTrue();
        Encoding.UTF8.GetString(rawBytes).Should().NotContain("legacy-plaintext-secret");
        Encoding.UTF8.GetString(rawBytes).Should().NotContain("top-secret-note");

        // 3. Reload cleanly with a fresh encrypted instance.
        using (var reloaded = new JsonSessionMemory(_files, NullLogger<JsonSessionMemory>.Instance, protector))
        {
            var items = await reloaded.ListAsync(projectId, null);
            items.Should().HaveCount(2);
            items.Select(i => i.Value).Should().Contain(["legacy-plaintext-secret", "top-secret-note"]);
        }

        // 4. Flip 1 byte in encrypted memories.json -> must fail safely and NEVER overwrite with empty state.
        var tampered = rawBytes.ToArray();
        tampered[^1] ^= 0x01;
        await File.WriteAllBytesAsync(memPath, tampered);

        using (var tamperedStore = new JsonSessionMemory(_files, NullLogger<JsonSessionMemory>.Instance, protector))
        {
            var act = () => tamperedStore.ListAsync(projectId, null);
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Failed to decrypt notes*");
        }

        // File must remain untouched (not replaced with empty array or re-encrypted empty state).
        (await File.ReadAllBytesAsync(memPath)).Should().Equal(tampered);
    }

    [Fact]
    public async Task JsonConversationStorage_EncryptsAtRest_MigratesLegacyPlaintext_AndFailsSafelyOnTamper()
    {
        var protector = CreatePlatformProtector(out var disposableProtector);
        using var _ = disposableProtector;

        // 1. Write legacy plaintext session file.
        var legacyStorage = new JsonConversationStorage(_files, NullLogger<JsonConversationStorage>.Instance);
        var conv = Conversation.Create("Legacy Secret Chat", "llama3", null, ChatProject.GeneralId)
            .WithMessage(Message.User("my private prompt"));
        await legacyStorage.SaveAsync(conv);

        var sessionFile = _files.GetFullPath(Path.Combine("sessions", $"{conv.Id}.json"));
        (await File.ReadAllTextAsync(sessionFile)).Should().Contain("my private prompt");

        // 2. Load via encrypted storage -> reads legacy plaintext seamlessly, encrypts on next save.
        var encryptedStorage = new JsonConversationStorage(_files, NullLogger<JsonConversationStorage>.Instance, protector);
        var loaded = await encryptedStorage.LoadAsync(conv.Id);
        loaded.Should().NotBeNull();
        loaded!.Messages.Should().ContainSingle(m => m.Content == "my private prompt");

        var updated = loaded.WithMessage(Message.Assistant("private answer", "llama3"));
        await encryptedStorage.SaveAsync(updated);

        var rawBytes = await File.ReadAllBytesAsync(sessionFile);
        DataProtectionEnvelope.IsProtectedEnvelope(rawBytes).Should().BeTrue();
        Encoding.UTF8.GetString(rawBytes).Should().NotContain("my private prompt");
        Encoding.UTF8.GetString(rawBytes).Should().NotContain("private answer");

        var reloaded = await encryptedStorage.LoadAsync(conv.Id);
        reloaded.Should().NotBeNull();
        reloaded!.Messages.Should().HaveCount(2);

        // 3. Flip 1 byte in encrypted session file -> LoadAsync returns null and leaves file untouched.
        var tampered = rawBytes.ToArray();
        tampered[^1] ^= 0x01;
        await File.WriteAllBytesAsync(sessionFile, tampered);

        (await encryptedStorage.LoadAsync(conv.Id)).Should().BeNull();
        (await encryptedStorage.LoadAllAsync()).Should().BeEmpty();
        (await File.ReadAllBytesAsync(sessionFile)).Should().Equal(tampered);
    }

    private IDataProtector CreatePlatformProtector(out IDisposable? disposable)
    {
        if (OperatingSystem.IsWindows())
        {
            var dpapi = new DpapiAesGcmDataProtector(_files, NullLogger<DpapiAesGcmDataProtector>.Instance);
            disposable = dpapi;
            return dpapi;
        }

        var ephemeral = new EphemeralAesGcmProtector();
        disposable = ephemeral;
        return ephemeral;
    }

    private sealed class EphemeralAesGcmProtector : IDataProtector, IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

        public bool IsEncryptionActive => true;

        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var output = new byte[DataProtectionEnvelope.HeaderSizeBytes + plaintext.Length];
            var magic = DataProtectionEnvelope.MagicV1;
            magic.CopyTo(output.AsSpan(0, magic.Length));
            var nonce = output.AsSpan(magic.Length, DataProtectionEnvelope.NonceSizeBytes);
            RandomNumberGenerator.Fill(nonce);
            var tag = output.AsSpan(magic.Length + DataProtectionEnvelope.NonceSizeBytes, DataProtectionEnvelope.TagSizeBytes);
            var ciphertext = output.AsSpan(DataProtectionEnvelope.HeaderSizeBytes);
            using var aes = new AesGcm(_key, DataProtectionEnvelope.TagSizeBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData: magic);
            return output;
        }

        public byte[] Unprotect(ReadOnlySpan<byte> ciphertext)
        {
            if (ciphertext.Length < DataProtectionEnvelope.HeaderSizeBytes
                || !DataProtectionEnvelope.IsProtectedEnvelope(ciphertext))
            {
                throw new CryptographicException("Invalid envelope");
            }

            var magic = DataProtectionEnvelope.MagicV1;
            var nonce = ciphertext.Slice(magic.Length, DataProtectionEnvelope.NonceSizeBytes);
            var tag = ciphertext.Slice(magic.Length + DataProtectionEnvelope.NonceSizeBytes, DataProtectionEnvelope.TagSizeBytes);
            var payload = ciphertext[DataProtectionEnvelope.HeaderSizeBytes..];
            var plaintext = new byte[payload.Length];
            using var aes = new AesGcm(_key, DataProtectionEnvelope.TagSizeBytes);
            aes.Decrypt(nonce, payload, tag, plaintext, associatedData: magic);
            return plaintext;
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(_key);
    }
}
