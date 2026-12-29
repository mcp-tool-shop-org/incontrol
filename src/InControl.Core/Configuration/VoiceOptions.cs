namespace InControl.Core.Configuration;

/// <summary>
/// Configuration options for the voice engine.
/// </summary>
public sealed class VoiceOptions
{
    /// <summary>
    /// Configuration section name.
    /// </summary>
    public const string SectionName = "Voice";

    /// <summary>
    /// Whether to automatically speak assistant responses.
    /// </summary>
    public bool AutoSpeak { get; set; } = true;

    /// <summary>
    /// Default voice identifier (e.g. "af_bella").
    /// </summary>
    public string DefaultVoice { get; set; } = "af_bella";

    /// <summary>
    /// Audio volume (0.0 to 1.0).
    /// </summary>
    public float Volume { get; set; } = 0.8f;

    /// <summary>
    /// Speech speed multiplier (0.5 to 2.0).
    /// </summary>
    public float Speed { get; set; } = 1.0f;

    /// <summary>
    /// Whether to use GPU acceleration (DirectML) when available.
    /// Falls back to CPU if GPU is not available.
    /// </summary>
    public bool UseGpu { get; set; } = true;

    /// <summary>
    /// Default maximum allowed ONNX model size in bytes (512 MB).
    /// </summary>
    public const long DefaultMaxModelBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Default finite download timeout in seconds (5 minutes).
    /// </summary>
    public const int DefaultDownloadTimeoutSeconds = 300;

    /// <summary>
    /// Optional custom path to the ONNX model file.
    /// When null, uses the model cached or downloaded by the application.
    /// </summary>
    public string? ModelPath { get; set; }

    /// <summary>
    /// Optional expected SHA-256 hex digest for the ONNX model file.
    /// When null and using the default remote download, the service enforces its pinned
    /// SHA-256 digest for the bundled release asset.
    /// </summary>
    public string? ExpectedSha256 { get; set; }

    /// <summary>
    /// Maximum number of bytes accepted when downloading or validating the cached model file.
    /// </summary>
    public long MaxModelBytes { get; set; } = DefaultMaxModelBytes;

    /// <summary>
    /// Finite HTTP timeout in seconds when downloading the model file.
    /// </summary>
    public int DownloadTimeoutSeconds { get; set; } = DefaultDownloadTimeoutSeconds;
}
