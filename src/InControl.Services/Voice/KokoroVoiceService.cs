using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using InControl.Core.Compute;
using InControl.Core.Configuration;
using InControl.Core.Storage;

namespace InControl.Services.Voice;

/// <summary>
/// Voice synthesis service using the KokoroSharp ONNX engine in-process.
/// KokoroSharp.CPU supplies the native ONNX runtime the session is constructed with.
/// No external speech server is used. The model is loaded from the application cache
/// (the LocalApplicationData InControl root DataPaths already uses), not the process working directory.
/// </summary>
public sealed class KokoroVoiceService : IVoiceService, IDisposable
{
    private readonly IOptions<VoiceOptions> _options;
    private readonly IAudioPlayer _audioPlayer;
    private readonly ILogger<KokoroVoiceService> _logger;
    private readonly HttpMessageHandler? _httpHandler;
    private readonly string? _cachePathOverride;
    private readonly Func<string, KokoroTTS>? _modelLoader;
    private readonly Func<bool>? _isOffline;
    private readonly SemaphoreSlim _speakLock = new(1, 1);
    private readonly SemaphoreSlim _playerLock = new(1, 1);
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _stateGate = new();

    private KokoroTTS? _engine;
    private CancellationTokenSource? _speakCts;
    private KokoroJob? _activeJob;
    private int _playbackEpoch;
    private bool _audioInitialized;

    /// <summary>
    /// Relative file name KokoroSharp 0.6.2 writes for <see cref="KModel.float32"/>.
    /// </summary>
    private const string WorkingDirectoryModelFileName = "kokoro.onnx";

    /// <summary>
    /// Where the downloaded model is kept. Present once voice has been used on this PC.
    /// </summary>
    public static string CachedModelPath => Path.Combine(DataPaths.Cache, WorkingDirectoryModelFileName);

    /// <summary>
    /// The float32 model KokoroSharp 0.6.2 itself downloads for <see cref="KModel.float32"/>.
    /// </summary>
    internal const string ModelDownloadUrl = "https://github.com/taylorchu/kokoro-onnx/releases/download/v0.2.0/kokoro.onnx";

    /// <summary>
    /// Pinned SHA-256 hex digest for the v0.2.0 float32 <c>kokoro.onnx</c> release asset (325,532,387 bytes).
    /// </summary>
    public const string DefaultModelSha256 = "7d5df8ecf7d4b1878015a32686053fd0eebe2bc377234608764cc0ef3636a6c5";

    private VoiceConnectionState _connectionState = VoiceConnectionState.Disconnected;
    private bool _isSpeaking;
    private List<string> _availableVoices = [];

    private const int SampleRate = 24000;

    /// <inheritdoc />
    public VoiceConnectionState ConnectionState
    {
        get => _connectionState;
        private set
        {
            if (_connectionState != value)
            {
                _connectionState = value;
                ConnectionStateChanged?.Invoke(this, value);
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<VoiceConnectionState>? ConnectionStateChanged;

    /// <inheritdoc />
    public bool IsSpeaking
    {
        get => _isSpeaking;
        private set
        {
            if (_isSpeaking != value)
            {
                _isSpeaking = value;
                if (value)
                    SpeakingStarted?.Invoke(this, EventArgs.Empty);
                else
                    SpeakingStopped?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? SpeakingStarted;

    /// <inheritdoc />
    public event EventHandler? SpeakingStopped;

    /// <inheritdoc />
    public IReadOnlyList<string> AvailableVoices => _availableVoices;

    public KokoroVoiceService(
        IOptions<VoiceOptions> options,
        IAudioPlayer audioPlayer,
        ILogger<KokoroVoiceService> logger)
        : this(options, audioPlayer, logger, httpHandler: null, cachePathOverride: null, modelLoader: null, isOffline: null)
    {
    }

    public KokoroVoiceService(
        IOptions<VoiceOptions> options,
        IAudioPlayer audioPlayer,
        ILogger<KokoroVoiceService> logger,
        Func<bool>? isOffline)
        : this(options, audioPlayer, logger, httpHandler: null, cachePathOverride: null, modelLoader: null, isOffline: isOffline)
    {
    }

    internal KokoroVoiceService(
        IOptions<VoiceOptions> options,
        IAudioPlayer audioPlayer,
        ILogger<KokoroVoiceService> logger,
        HttpMessageHandler? httpHandler,
        string? cachePathOverride = null,
        Func<string, KokoroTTS>? modelLoader = null,
        Func<bool>? isOffline = null)
    {
        _options = options;
        _audioPlayer = audioPlayer;
        _logger = logger;
        _httpHandler = httpHandler;
        _cachePathOverride = cachePathOverride;
        _modelLoader = modelLoader;
        _isOffline = isOffline;
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (ConnectionState == VoiceConnectionState.Connected)
            return;

        ConnectionState = VoiceConnectionState.Connecting;

        try
        {
            await EnsureEngineAsync(ct);
            ConnectionState = VoiceConnectionState.Connected;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to initialize voice engine");
            ConnectionState = VoiceConnectionState.Error;
        }
    }

    /// <inheritdoc />
    public async Task SpeakAsync(string text, string? voice = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        // Lazy-init engine if not connected yet
        if (ConnectionState != VoiceConnectionState.Connected)
        {
            await ConnectAsync(ct);
            if (ConnectionState != VoiceConnectionState.Connected)
            {
                _logger.LogDebug("Skipping speak — voice engine not available");
                return;
            }
        }

        // Claim this utterance and cancel the previous one before waiting on the setup lock,
        // so Stop and a second Speak are not stuck behind playback.
        var epoch = Interlocked.Increment(ref _playbackEpoch);
        CancelPublishedSpeech();
        await StopPlayerIfCurrentAsync(epoch);

        var lockHeld = false;
        CancellationTokenSource? speakCts = null;
        CancellationTokenRegistration registration = default;
        KokoroJob? job = null;
        try
        {
            await _speakLock.WaitAsync(ct);
            lockHeld = true;

            if (Volatile.Read(ref _playbackEpoch) != epoch)
            {
                ct.ThrowIfCancellationRequested();
                return;
            }

            await _playerLock.WaitAsync(ct);
            try
            {
                if (Volatile.Read(ref _playbackEpoch) != epoch)
                {
                    ct.ThrowIfCancellationRequested();
                    return;
                }

                if (!_audioInitialized)
                {
                    await _audioPlayer.InitializeAsync(SampleRate);
                    _audioInitialized = true;
                }
            }
            finally
            {
                _playerLock.Release();
            }

            if (Volatile.Read(ref _playbackEpoch) != epoch)
            {
                ct.ThrowIfCancellationRequested();
                return;
            }

            var opts = _options.Value;
            var voiceName = voice ?? opts.DefaultVoice;
            speakCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_stateGate)
            {
                _speakCts = speakCts;
            }

            IsSpeaking = true;

            _audioPlayer.Volume = opts.Volume;

            _logger.LogInformation(
                "Speaking: voice={Voice}, speed={Speed}, length={Length}chars",
                voiceName, opts.Speed, text.Length);

            var kokoroVoice = KokoroVoiceManager.GetVoice(voiceName);
            var tokens = Tokenizer.Tokenize(text, "en-us");
            var segments = SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig());

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var segmentCount = segments.Count;
            var completedSegments = 0;
            var localCts = speakCts;

            job = KokoroJob.Create(segments, kokoroVoice, opts.Speed, samples =>
            {
                try
                {
                    if (localCts.IsCancellationRequested || Volatile.Read(ref _playbackEpoch) != epoch)
                    {
                        tcs.TrySetCanceled();
                        return;
                    }

                    _logger.LogDebug("Audio segment received: {SampleCount} samples", samples.Length);
                    var pcmBytes = FloatToPcm16(samples);

                    // Hold the player lock so a stop or a newer speak cannot re-init between the check and the submit.
                    _playerLock.Wait();
                    try
                    {
                        if (localCts.IsCancellationRequested
                            || Volatile.Read(ref _playbackEpoch) != epoch
                            || !_audioInitialized)
                        {
                            tcs.TrySetCanceled();
                            return;
                        }

                        _audioPlayer.SubmitSamples(pcmBytes);
                    }
                    finally
                    {
                        _playerLock.Release();
                    }

                    if (Interlocked.Increment(ref completedSegments) >= segmentCount)
                    {
                        _logger.LogDebug("All {Count} segments complete", segmentCount);
                        tcs.TrySetResult();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in audio callback");
                    tcs.TrySetException(ex);
                }
            });

            registration = localCts.Token.Register(() =>
            {
                try
                {
                    job.Cancel();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error cancelling speech job");
                }

                tcs.TrySetCanceled();
                if (Volatile.Read(ref _playbackEpoch) == epoch)
                    _ = StopPlayerIfCurrentAsync(epoch);
            });

            lock (_stateGate)
            {
                _activeJob = job;
            }

            if (Volatile.Read(ref _playbackEpoch) != epoch || localCts.IsCancellationRequested)
            {
                job.Cancel();
                tcs.TrySetCanceled();
            }
            else
            {
                if (_engine is null)
                    throw new InvalidOperationException("Voice engine is not loaded.");

                _engine.EnqueueJob(job);
                if (segmentCount == 0)
                    tcs.TrySetResult();
            }

            // Playback wait must not hold the setup lock, or Stop cannot cancel this utterance.
            _speakLock.Release();
            lockHeld = false;

            await tcs.Task;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug("Speech cancelled");
            await StopPlayerIfCurrentAsync(epoch);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Speech cancelled");
            await StopPlayerIfCurrentAsync(epoch);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Speech failed");
            ConnectionState = VoiceConnectionState.Error;
            await StopPlayerIfCurrentAsync(epoch);
            throw;
        }
        finally
        {
            if (lockHeld)
                _speakLock.Release();

            registration.Dispose();
            var clearSpeaking = false;
            lock (_stateGate)
            {
                if (Volatile.Read(ref _playbackEpoch) == epoch)
                {
                    if (ReferenceEquals(_speakCts, speakCts))
                        _speakCts = null;
                    if (ReferenceEquals(_activeJob, job))
                        _activeJob = null;
                    clearSpeaking = true;
                }
            }

            if (clearSpeaking && Volatile.Read(ref _playbackEpoch) == epoch)
                IsSpeaking = false;

            speakCts?.Dispose();
        }
    }

    /// <inheritdoc />
    public async Task StopSpeakingAsync(CancellationToken ct = default)
    {
        // A cancelled caller token must not skip the stop. Playback is cleared either way.
        _ = ct;
        var epoch = Interlocked.Increment(ref _playbackEpoch);
        CancelPublishedSpeech();
        await StopPlayerIfCurrentAsync(epoch);
        if (Volatile.Read(ref _playbackEpoch) == epoch)
            IsSpeaking = false;
    }

    private void CancelPublishedSpeech()
    {
        CancellationTokenSource? cts;
        KokoroJob? job;
        lock (_stateGate)
        {
            cts = _speakCts;
            job = _activeJob;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The utterance already finished and disposed its source.
        }

        try
        {
            job?.Cancel();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error cancelling speech job");
        }
    }

    private async Task StopPlayerIfCurrentAsync(int epoch)
    {
        await _playerLock.WaitAsync();
        try
        {
            if (Volatile.Read(ref _playbackEpoch) != epoch)
                return;

            try
            {
                await _audioPlayer.StopAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error stopping audio player");
            }

            _audioInitialized = false;
        }
        finally
        {
            _playerLock.Release();
        }
    }

    /// <summary>
    /// Ensures the ONNX engine is loaded. Thread-safe, one-time initialization.
    /// </summary>
    private async Task EnsureEngineAsync(CancellationToken ct = default)
    {
        if (_engine is not null)
            return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_engine is not null)
                return;

            var opts = _options.Value;

            _logger.LogInformation("Loading voice engine (CPU)...");

            // Voices ship beside the exe. A packaged launch starts in System32, so never use a relative path.
            KokoroVoiceManager.LoadVoicesFromPath(Path.Combine(AppContext.BaseDirectory, "voices"));

            _engine = await LoadModelAsync(opts, ct);

            // Populate available voices
            _availableVoices = KokoroVoiceManager.Voices
                .Select(v => v.Name)
                .Order()
                .ToList();

            _logger.LogInformation(
                "Voice engine loaded: {VoiceCount} voices available",
                _availableVoices.Count);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<KokoroTTS> LoadModelAsync(VoiceOptions opts, CancellationToken ct)
    {
        var modelPath = await EnsureModelFileAsync(opts, ct);
        return _modelLoader is not null
            ? _modelLoader(modelPath)
            : KokoroTTS.LoadModel(modelPath);
    }

    /// <summary>
    /// Resolves, downloads if needed, and SHA-256-verifies the ONNX model file before loading.
    /// Corrupted or mismatched cached files and partial downloads are deleted immediately.
    /// </summary>
    internal async Task<string> EnsureModelFileAsync(VoiceOptions opts, CancellationToken ct)
    {
        var maxBytes = opts.MaxModelBytes > 0 ? opts.MaxModelBytes : VoiceOptions.DefaultMaxModelBytes;

        if (!string.IsNullOrWhiteSpace(opts.ModelPath))
        {
            var customPath = Path.GetFullPath(opts.ModelPath);
            if (!File.Exists(customPath))
                throw new FileNotFoundException($"Configured voice model not found: {customPath}", customPath);

            if (!string.IsNullOrWhiteSpace(opts.ExpectedSha256))
            {
                var expectedCustom = NormalizeSha256(opts.ExpectedSha256);
                await VerifyFileIntegrityAsync(customPath, expectedCustom, maxBytes, deleteOnMismatch: false, ct);
            }

            return customPath;
        }

        var expectedHash = NormalizeSha256(string.IsNullOrWhiteSpace(opts.ExpectedSha256)
            ? DefaultModelSha256
            : opts.ExpectedSha256);

        var cachePath = !string.IsNullOrWhiteSpace(_cachePathOverride)
            ? Path.GetFullPath(_cachePathOverride)
            : Path.GetFullPath(Path.Combine(DataPaths.Cache, WorkingDirectoryModelFileName));

        var cacheDir = Path.GetDirectoryName(cachePath);
        if (!string.IsNullOrEmpty(cacheDir))
            Directory.CreateDirectory(cacheDir);

        if (File.Exists(cachePath))
        {
            await VerifyFileIntegrityAsync(cachePath, expectedHash, maxBytes, deleteOnMismatch: true, ct);
            DeleteWorkingDirectoryCopy(cachePath);
            return cachePath;
        }

        if (_isOffline?.Invoke() == true)
        {
            throw new OfflineModeException(new Uri(ModelDownloadUrl));
        }

        // KokoroSharp 0.6.2 downloads beside the process, which is read-only in an MSIX install.
        // Fetch the same float32 file straight into the app cache instead.
        var timeoutSeconds = opts.DownloadTimeoutSeconds > 0
            ? opts.DownloadTimeoutSeconds
            : VoiceOptions.DefaultDownloadTimeoutSeconds;

        await DownloadModelAsync(cachePath, expectedHash, maxBytes, TimeSpan.FromSeconds(timeoutSeconds), ct);
        return cachePath;
    }

    private async Task DownloadModelAsync(
        string cachePath,
        string expectedSha256,
        long maxBytes,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var partial = cachePath + ".part";
        _logger.LogInformation("Downloading voice model from {Url}", ModelDownloadUrl);

        try
        {
            using var http = CreateDownloadClient(timeout);

            using var response = await http.GetAsync(ModelDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            {
                throw new InvalidDataException(
                    $"Voice model download size ({contentLength} bytes) exceeds maximum allowed ({maxBytes} bytes).");
            }

            string actualHash;
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var target = new FileStream(
                partial,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous))
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;

                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    totalRead += read;
                    if (totalRead > maxBytes)
                    {
                        throw new InvalidDataException(
                            $"Voice model download exceeded maximum allowed size of {maxBytes} bytes.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                await target.FlushAsync(ct);
                actualHash = Convert.ToHexString(hasher.GetCurrentHash()).ToLowerInvariant();
            }

            if (!DigestsMatch(actualHash, expectedSha256))
            {
                throw new InvalidDataException(
                    $"Voice model SHA-256 mismatch: expected {expectedSha256}, got {actualHash}.");
            }

            File.Move(partial, cachePath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(partial);
            throw;
        }
    }

    internal HttpClient CreateDownloadClient(TimeSpan timeout)
    {
        if (_httpHandler is not null)
        {
            return new HttpClient(_httpHandler, disposeHandler: false) { Timeout = timeout };
        }

        if (_isOffline is not null)
        {
            var gated = new OfflineHttpMessageHandler(_isOffline, new HttpClientHandler());
            return new HttpClient(gated, disposeHandler: true) { Timeout = timeout };
        }

        return new HttpClient { Timeout = timeout };
    }

    private async Task VerifyFileIntegrityAsync(
        string filePath,
        string expectedSha256,
        long maxBytes,
        bool deleteOnMismatch,
        CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > maxBytes)
            {
                throw new InvalidDataException(
                    $"Voice model file '{Path.GetFileName(filePath)}' ({info.Length} bytes) exceeds maximum allowed ({maxBytes} bytes).");
            }

            string actualHash;
            await using (var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous))
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;

                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    totalRead += read;
                    if (totalRead > maxBytes)
                    {
                        throw new InvalidDataException(
                            $"Voice model file exceeded maximum allowed size of {maxBytes} bytes.");
                    }

                    hasher.AppendData(buffer, 0, read);
                }

                actualHash = Convert.ToHexString(hasher.GetCurrentHash()).ToLowerInvariant();
            }

            if (!DigestsMatch(actualHash, expectedSha256))
            {
                throw new InvalidDataException(
                    $"Voice model SHA-256 mismatch: expected {expectedSha256}, got {actualHash}.");
            }
        }
        catch (InvalidDataException)
        {
            if (deleteOnMismatch)
            {
                _logger.LogWarning("Removing corrupted or mismatched cached voice model at {Path}", filePath);
                TryDeleteFile(filePath);
            }

            throw;
        }
    }

    private static string NormalizeSha256(string hex)
    {
        var normalized = hex.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || !normalized.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected SHA-256 digest must be a 64-character hexadecimal string.", nameof(hex));

        return normalized;
    }

    private static bool DigestsMatch(string actualHex, string expectedHex)
    {
        var actualBytes = Convert.FromHexString(actualHex);
        var expectedBytes = Convert.FromHexString(expectedHex);
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of corrupt or partial file.
        }
    }

    private static void DeleteWorkingDirectoryCopy(string cachePath)
    {
        var downloaded = Path.GetFullPath(WorkingDirectoryModelFileName);
        if (!File.Exists(downloaded))
            return;

        if (string.Equals(downloaded, cachePath, StringComparison.OrdinalIgnoreCase))
            return;

        File.Delete(downloaded);
    }

    /// <summary>
    /// Converts float audio samples [-1.0, 1.0] to 16-bit PCM bytes.
    /// </summary>
    private static byte[] FloatToPcm16(float[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short pcm = (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), pcm);
        }
        return bytes;
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _playbackEpoch);
        try
        {
            CancelPublishedSpeech();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error cancelling speech during dispose");
        }

        _speakCts?.Dispose();
        _speakLock.Dispose();
        _playerLock.Dispose();
        _initLock.Dispose();
        _engine?.Dispose();
    }
}
