using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using InControl.Core.Assistant;
using InControl.Core.State;
using InControl.Core.Storage;
using InControl.Services.Interfaces;

namespace InControl.Services.Storage;

/// <summary>
/// Stores remembered notes in a single JSON file under the app data root,
/// encrypting at rest when an active <see cref="IDataProtector"/> is configured.
/// </summary>
public sealed class JsonSessionMemory : ISessionMemory, IDisposable
{
    private const string FileName = "memories.json";
    private static readonly TimeSpan DefaultRecallFlushDelay = TimeSpan.FromSeconds(2);

    private readonly IFileStore _files;
    private readonly ILogger<JsonSessionMemory> _logger;
    private readonly IDataProtector _protector;
    private readonly bool _encryptAtRest;
    private readonly TimeSpan _recallFlushDelay;
    private readonly List<AssistantMemoryItem> _items = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _flushScheduleGate = new();

    private CancellationTokenSource? _pendingFlushCts;
    private bool _loaded;
    private bool _dirty;
    private bool _disposed;

    public JsonSessionMemory(
        IFileStore files,
        ILogger<JsonSessionMemory> logger,
        IDataProtector? protector = null,
        bool encryptAtRest = true)
        : this(files, logger, protector, encryptAtRest, DefaultRecallFlushDelay)
    {
    }

    internal JsonSessionMemory(
        IFileStore files,
        ILogger<JsonSessionMemory> logger,
        IDataProtector? protector,
        bool encryptAtRest,
        TimeSpan recallFlushDelay)
    {
        _files = files;
        _logger = logger;
        _protector = protector ?? NoOpDataProtector.Instance;
        _encryptAtRest = encryptAtRest;
        _recallFlushDelay = recallFlushDelay < TimeSpan.Zero ? TimeSpan.Zero : recallFlushDelay;
    }

    public async Task EnsureAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_loaded)
                return;

            await LoadUnlockedAsync(ct);
            _loaded = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AssistantMemoryItem> RememberAsync(AssistantMemoryItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await EnsureAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            var stored = Clean(item);
            var index = _items.FindIndex(existing => existing.Id == stored.Id);
            if (index >= 0)
                _items[index] = stored;
            else
                _items.Add(stored);

            CancelPendingFlushTimer();
            await SaveUnlockedAsync(ct);
            _dirty = false;
            return stored;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ForgetAsync(Guid id, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            var removed = _items.RemoveAll(item => item.Id == id) > 0;
            if (removed || _dirty)
            {
                CancelPendingFlushTimer();
                await SaveUnlockedAsync(ct);
                _dirty = false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ForgetSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            var removed = _items.RemoveAll(item => item.SessionId == sessionId) > 0;
            if (removed || _dirty)
            {
                CancelPendingFlushTimer();
                await SaveUnlockedAsync(ct);
                _dirty = false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AssistantMemoryItem>> ListAsync(
        Guid projectId,
        Guid? sessionId,
        CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            return Visible(projectId, sessionId)
                .OrderByDescending(item => item.LastAccessedAt)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> BuildRecallAsync(
        Guid projectId,
        Guid? sessionId,
        string? instructions,
        string? query,
        CancellationToken ct = default)
    {
        try
        {
            await EnsureAsync(ct);
            await _gate.WaitAsync(ct);
            try
            {
                var selected = MemoryRecall.Select(_items, projectId, sessionId, query);
                if (selected.Count > 0)
                {
                    var now = DateTimeOffset.UtcNow;
                    var chosen = selected.Select(note => note.Id).ToHashSet();
                    for (var i = 0; i < _items.Count; i++)
                    {
                        if (chosen.Contains(_items[i].Id))
                            _items[i] = _items[i] with { LastAccessedAt = now };
                    }

                    // Keep recall off the disk critical path; coalesce LastAccessedAt updates asynchronously.
                    _dirty = true;
                    ScheduleDebouncedFlush();
                }

                return MemoryRecall.Format(instructions, selected);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Recall failed");
            return string.Empty;
        }
    }

    internal async Task FlushPendingAsync(CancellationToken ct = default)
    {
        CancelPendingFlushTimer();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_loaded || !_dirty)
                return;

            await SaveUnlockedAsync(ct).ConfigureAwait(false);
            _dirty = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        lock (_flushScheduleGate)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_pendingFlushCts is not null)
            {
                try { _pendingFlushCts.Cancel(); } catch (ObjectDisposedException) { }
                _pendingFlushCts.Dispose();
                _pendingFlushCts = null;
            }
        }

        // Flush dirty LastAccessedAt updates safely on dispose without ever overwriting an unloaded/corrupt file.
        try
        {
            Task.Run(async () =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_loaded && _dirty)
                    {
                        await SaveUnlockedAsync(CancellationToken.None).ConfigureAwait(false);
                        _dirty = false;
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not flush pending recalled notes on dispose");
        }

        _gate.Dispose();
    }

    private void ScheduleDebouncedFlush()
    {
        CancellationToken token;
        lock (_flushScheduleGate)
        {
            if (_disposed)
                return;

            if (_pendingFlushCts is not null)
            {
                try { _pendingFlushCts.Cancel(); } catch (ObjectDisposedException) { }
                _pendingFlushCts.Dispose();
            }

            _pendingFlushCts = new CancellationTokenSource();
            token = _pendingFlushCts.Token;
        }

        _ = FlushAfterDelayAsync(token);
    }

    private void CancelPendingFlushTimer()
    {
        lock (_flushScheduleGate)
        {
            if (_pendingFlushCts is not null)
            {
                try { _pendingFlushCts.Cancel(); } catch (ObjectDisposedException) { }
                _pendingFlushCts.Dispose();
                _pendingFlushCts = null;
            }
        }
    }

    private async Task FlushAfterDelayAsync(CancellationToken token)
    {
        try
        {
            if (_recallFlushDelay > TimeSpan.Zero)
                await Task.Delay(_recallFlushDelay, token).ConfigureAwait(false);

            if (token.IsCancellationRequested || _disposed)
                return;

            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_loaded || !_dirty || _disposed)
                    return;

                await SaveUnlockedAsync(token).ConfigureAwait(false);
                _dirty = false;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Coalesced by a newer recall, explicit write, or disposal.
        }
        catch (ObjectDisposedException)
        {
            // Store was disposed before the debounced flush ran.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save recalled notes");
        }
    }

    private IEnumerable<AssistantMemoryItem> Visible(Guid projectId, Guid? sessionId)
    {
        return _items.Where(item =>
            item.ProjectId == projectId
            && (item.SessionId is null || item.SessionId == sessionId));
    }

    private async Task LoadUnlockedAsync(CancellationToken ct)
    {
        if (!await _files.ExistsAsync(FileName, ct))
        {
            _items.Clear();
            return;
        }

        var read = await _files.ReadBytesAsync(FileName, ct);
        if (read.IsFailure)
        {
            _logger.LogWarning("Could not read notes: {Error}", read.Error.Message);
            throw new InvalidOperationException($"Failed to read notes: {read.Error.Message}");
        }

        string json;
        var rawBytes = read.Value;
        if (DataProtectionEnvelope.IsProtectedEnvelope(rawBytes))
        {
            if (!_protector.IsEncryptionActive)
            {
                _logger.LogError("Encrypted notes file cannot be decrypted because at-rest encryption is inactive");
                throw new InvalidOperationException("Failed to decrypt notes: data protector is not active.");
            }

            try
            {
                var plaintext = _protector.Unprotect(rawBytes);
                json = DecodeUtf8(plaintext);
            }
            catch (CryptographicException ex)
            {
                _logger.LogError(ex, "Encrypted notes file failed integrity verification or decryption");
                throw new InvalidOperationException($"Failed to decrypt notes: {ex.Message}", ex);
            }
        }
        else
        {
            // Transparently read legacy plaintext JSON files; next save upgrades to encrypted storage.
            json = DecodeUtf8(rawBytes);
        }

        var parsed = StateSerializer.Deserialize<List<AssistantMemoryItem>>(json);
        var list = parsed.Value;
        if (parsed.IsFailure || list is null)
        {
            var detail = parsed.IsFailure ? parsed.Error.Message : "empty";
            _logger.LogWarning("Could not read notes: {Error}", detail);
            throw new InvalidOperationException($"Failed to read notes: {detail}");
        }

        _items.Clear();
        _items.AddRange(list.Where(item => !string.IsNullOrWhiteSpace(item.Value)));
    }

    private async Task SaveUnlockedAsync(CancellationToken ct)
    {
        var json = StateSerializer.Serialize(_items.ToList());
        if (_encryptAtRest && _protector.IsEncryptionActive)
        {
            var plaintext = Encoding.UTF8.GetBytes(json);
            var protectedBytes = _protector.Protect(plaintext);
            var writeBytes = await _files.WriteBytesAsync(FileName, protectedBytes, ct);
            if (writeBytes.IsFailure)
                throw new InvalidOperationException($"Failed to save notes: {writeBytes.Error.Message}");
            return;
        }

        var write = await _files.WriteTextAsync(FileName, json, ct);
        if (write.IsFailure)
            throw new InvalidOperationException($"Failed to save notes: {write.Error.Message}");
    }

    private static string DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        return Encoding.UTF8.GetString(bytes);
    }

    private static AssistantMemoryItem Clean(AssistantMemoryItem item)
    {
        var value = item.Value.Trim();
        if (value.Length == 0)
            throw new ArgumentException("A note needs text.");

        if (value.Length > 4000)
            value = value[..4000];

        var key = item.Key.Trim();
        if (key.Length == 0)
            key = value.Length <= 48 ? value : value[..48];
        else if (key.Length > 80)
            key = key[..80];

        return item with { Key = key, Value = value };
    }
}
