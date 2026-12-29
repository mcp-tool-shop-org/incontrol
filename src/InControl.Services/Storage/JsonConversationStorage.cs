using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using InControl.Core.Models;
using InControl.Core.State;
using InControl.Core.Storage;
using InControl.Services.Interfaces;

namespace InControl.Services.Storage;

/// <summary>
/// JSON file-based implementation of conversation persistence.
/// Each conversation is stored as a separate JSON file under the sessions directory,
/// encrypted at rest when an active <see cref="IDataProtector"/> is configured.
/// </summary>
public sealed class JsonConversationStorage : IConversationStorage
{
    private readonly IFileStore _fileStore;
    private readonly ILogger<JsonConversationStorage> _logger;
    private readonly IDataProtector _protector;
    private readonly bool _encryptAtRest;
    private const string SessionsDir = "sessions";

    public JsonConversationStorage(
        IFileStore fileStore,
        ILogger<JsonConversationStorage> logger,
        IDataProtector? protector = null,
        bool encryptAtRest = true)
    {
        _fileStore = fileStore;
        _logger = logger;
        _protector = protector ?? NoOpDataProtector.Instance;
        _encryptAtRest = encryptAtRest;
    }

    /// <inheritdoc />
    public async Task SaveAsync(Conversation conversation, CancellationToken ct = default)
    {
        var json = StateSerializer.Serialize(conversation);
        var path = GetPath(conversation.Id);

        if (_encryptAtRest && _protector.IsEncryptionActive)
        {
            var plaintext = Encoding.UTF8.GetBytes(json);
            var protectedBytes = _protector.Protect(plaintext);
            var encryptedResult = await _fileStore.WriteBytesAsync(path, protectedBytes, ct);
            if (encryptedResult.IsFailure)
            {
                _logger.LogError("Failed to save conversation {Id}: {Error}", conversation.Id, encryptedResult.Error.Message);
                throw new InvalidOperationException($"Failed to save conversation: {encryptedResult.Error.Message}");
            }
        }
        else
        {
            var result = await _fileStore.WriteTextAsync(path, json, ct);
            if (result.IsFailure)
            {
                _logger.LogError("Failed to save conversation {Id}: {Error}", conversation.Id, result.Error.Message);
                throw new InvalidOperationException($"Failed to save conversation: {result.Error.Message}");
            }
        }

        _logger.LogDebug("Saved conversation {Id}: {Title}", conversation.Id, conversation.Title);
    }

    /// <inheritdoc />
    public async Task<Conversation?> LoadAsync(Guid id, CancellationToken ct = default)
    {
        var path = GetPath(id);

        if (!await _fileStore.ExistsAsync(path, ct))
            return null;

        var result = await _fileStore.ReadBytesAsync(path, ct);
        if (result.IsFailure)
        {
            _logger.LogError("Failed to load conversation {Id}: {Error}", id, result.Error.Message);
            return null;
        }

        var json = TryUnprotectOrDecodeUtf8(result.Value, path);
        if (json is null)
            return null;

        var deserialized = StateSerializer.Deserialize<Conversation>(json);
        if (deserialized.IsFailure)
        {
            _logger.LogError("Failed to deserialize conversation {Id}: {Error}", id, deserialized.Error.Message);
            return null;
        }

        return deserialized.Value;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Conversation>> LoadAllAsync(CancellationToken ct = default)
    {
        var conversations = new List<Conversation>();

        var filesResult = await _fileStore.ListFilesAsync(SessionsDir, "*.json", ct);
        if (filesResult.IsFailure)
        {
            _logger.LogWarning("Failed to list session files: {Error}", filesResult.Error.Message);
            return conversations;
        }

        foreach (var filePath in filesResult.Value)
        {
            try
            {
                // A cancelled read comes back as a failed result. Stop instead of
                // returning a partial list as if the rest were corrupt.
                ct.ThrowIfCancellationRequested();
                var bytesResult = await _fileStore.ReadBytesAsync(filePath, ct);
                ct.ThrowIfCancellationRequested();
                if (bytesResult.IsFailure) continue;

                var json = TryUnprotectOrDecodeUtf8(bytesResult.Value, filePath);
                if (json is null) continue;

                var deserialized = StateSerializer.Deserialize<Conversation>(json);
                if (deserialized.IsSuccess)
                {
                    conversations.Add(deserialized.Value);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping corrupt session file: {Path}", filePath);
            }
        }

        // Return sorted by most recently modified
        return conversations.OrderByDescending(c => c.ModifiedAt).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var path = GetPath(id);

        if (!await _fileStore.ExistsAsync(path, ct))
            return false;

        var result = await _fileStore.DeleteAsync(path, ct);
        if (result.IsFailure)
        {
            _logger.LogError("Failed to delete conversation {Id}: {Error}", id, result.Error.Message);
            return false;
        }

        _logger.LogInformation("Deleted conversation {Id}", id);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct = default)
    {
        return await _fileStore.ExistsAsync(GetPath(id), ct);
    }

    /// <inheritdoc />
    public async Task<string> ExportAsync(Guid id, CancellationToken ct = default)
    {
        var conversation = await LoadAsync(id, ct)
            ?? throw new KeyNotFoundException($"Conversation {id} not found");

        return StateSerializer.Serialize(conversation);
    }

    /// <inheritdoc />
    public Task<Conversation> ImportAsync(string json, CancellationToken ct = default)
    {
        var result = StateSerializer.Deserialize<Conversation>(json);
        if (result.IsFailure)
        {
            throw new InvalidOperationException($"Invalid conversation JSON: {result.Error.Message}");
        }

        // Assign a new ID to avoid collisions
        var imported = result.Value with { Id = Guid.NewGuid() };
        return Task.FromResult(imported);
    }

    private string? TryUnprotectOrDecodeUtf8(byte[] rawBytes, string path)
    {
        if (DataProtectionEnvelope.IsProtectedEnvelope(rawBytes))
        {
            if (!_protector.IsEncryptionActive)
            {
                _logger.LogError("Encrypted session file {Path} cannot be decrypted because at-rest encryption is inactive", path);
                return null;
            }

            try
            {
                var plaintext = _protector.Unprotect(rawBytes);
                return DecodeUtf8(plaintext);
            }
            catch (CryptographicException ex)
            {
                _logger.LogError(ex, "Encrypted session file {Path} failed integrity verification or decryption", path);
                return null;
            }
        }

        // Transparently read legacy plaintext JSON files; next save upgrades to encrypted storage.
        return DecodeUtf8(rawBytes);
    }

    private static string DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        return Encoding.UTF8.GetString(bytes);
    }

    private static string GetPath(Guid id) => Path.Combine(SessionsDir, $"{id}.json");
}
