namespace InControl.Services.Voice;

/// <summary>
/// Cross-platform no-op voice service used as the fallback engine on non-Windows targets
/// where <c>System.Speech</c> is unavailable.
/// </summary>
public sealed class NullVoiceService : IVoiceService
{
    public VoiceConnectionState ConnectionState => VoiceConnectionState.Disconnected;

    public event EventHandler<VoiceConnectionState>? ConnectionStateChanged
    {
        add { }
        remove { }
    }

    public bool IsSpeaking => false;

    public event EventHandler? SpeakingStarted
    {
        add { }
        remove { }
    }

    public event EventHandler? SpeakingStopped
    {
        add { }
        remove { }
    }

    public IReadOnlyList<string> AvailableVoices => [];

    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task SpeakAsync(string text, string? voice = null, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopSpeakingAsync(CancellationToken ct = default) => Task.CompletedTask;
}
