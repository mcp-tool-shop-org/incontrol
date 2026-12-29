using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using InControl.Core.Models;

namespace InControl.ViewModels;

/// <summary>
/// ViewModel for displaying a single message.
/// Buffers streamed answer and thinking tokens in <see cref="StringBuilder"/> instances
/// and flushes property notifications in batches to avoid per-token UI and allocation churn.
/// </summary>
public partial class MessageViewModel : ObservableObject
{
    /// <summary>
    /// Default batching interval for streaming content and thinking updates.
    /// </summary>
    public static readonly TimeSpan DefaultFlushInterval = TimeSpan.FromMilliseconds(120);

    private readonly object _bufferGate = new();
    private readonly StringBuilder _contentBuilder = new();
    private readonly StringBuilder _thinkingBuilder = new();
    private readonly TimeSpan _flushInterval;

    private string _contentSnapshot;
    private string _thinkingSnapshot = string.Empty;
    private bool _contentDirty;
    private bool _thinkingDirty;
    private bool _contentNotifyPending;
    private bool _thinkingNotifyPending;
    private long _lastFlushTimestamp;
    private Timer? _flushTimer;
    private bool _timerArmed;

    /// <summary>
    /// The underlying message.
    /// </summary>
    public Message Message { get; private set; }

    /// <summary>
    /// The message ID.
    /// </summary>
    public Guid Id => Message.Id;

    /// <summary>
    /// The message role.
    /// </summary>
    public MessageRole Role => Message.Role;

    /// <summary>
    /// The message content.
    /// </summary>
    public string Content
    {
        get
        {
            lock (_bufferGate)
            {
                if (_contentDirty)
                {
                    _contentSnapshot = _contentBuilder.ToString();
                    _contentDirty = false;
                }

                return _contentSnapshot;
            }
        }
        set
        {
            bool changed;
            lock (_bufferGate)
            {
                var next = value ?? string.Empty;
                var current = _contentDirty ? _contentBuilder.ToString() : _contentSnapshot;
                changed = !string.Equals(current, next, StringComparison.Ordinal);
                _contentBuilder.Clear();
                _contentBuilder.Append(next);
                _contentSnapshot = next;
                _contentDirty = false;
                _contentNotifyPending = false;
            }

            if (changed)
            {
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// When the message was created.
    /// </summary>
    public DateTimeOffset CreatedAt => Message.CreatedAt;

    /// <summary>
    /// The model that generated this message (for assistant messages).
    /// </summary>
    public string? Model => Message.Model;

    /// <summary>
    /// Whether the message is currently being streamed.
    /// </summary>
    [ObservableProperty]
    private bool _isStreaming;

    /// <summary>
    /// A reasoning model's thinking for this reply. Shown while it streams; not saved.
    /// </summary>
    public string Thinking
    {
        get
        {
            lock (_bufferGate)
            {
                if (_thinkingDirty)
                {
                    _thinkingSnapshot = _thinkingBuilder.ToString();
                    _thinkingDirty = false;
                }

                return _thinkingSnapshot;
            }
        }
        set
        {
            bool changed;
            lock (_bufferGate)
            {
                var next = value ?? string.Empty;
                var current = _thinkingDirty ? _thinkingBuilder.ToString() : _thinkingSnapshot;
                changed = !string.Equals(current, next, StringComparison.Ordinal);
                _thinkingBuilder.Clear();
                _thinkingBuilder.Append(next);
                _thinkingSnapshot = next;
                _thinkingDirty = false;
                _thinkingNotifyPending = false;
            }

            if (changed)
            {
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Appends streamed thinking using a <see cref="StringBuilder"/> buffer flushed on a batched interval.
    /// </summary>
    public void AppendThinking(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        if (!IsStreaming)
        {
            lock (_bufferGate)
            {
                _thinkingBuilder.Append(chunk);
                _thinkingSnapshot = _thinkingBuilder.ToString();
                _thinkingDirty = false;
                _thinkingNotifyPending = false;
            }

            OnPropertyChanged(nameof(Thinking));
            return;
        }

        var flushNow = false;
        lock (_bufferGate)
        {
            _thinkingBuilder.Append(chunk);
            _thinkingDirty = true;
            _thinkingNotifyPending = true;
            flushNow = ShouldFlushNowOrArmTimerLocked();
        }

        if (flushNow)
        {
            FlushStreamingUpdates();
        }
    }

    /// <summary>
    /// One line per tool the model used for this reply, such as a web search. Shown, not saved.
    /// </summary>
    [ObservableProperty]
    private string _activity = string.Empty;

    /// <summary>
    /// Adds a line of tool activity.
    /// </summary>
    public void AddActivity(string line) => Activity = Activity.Length == 0 ? line : Activity + Environment.NewLine + line;

    /// <summary>
    /// Whether this message is currently being spoken aloud.
    /// </summary>
    [ObservableProperty]
    private bool _isSpeaking;

    /// <summary>
    /// Whether this message can be spoken (assistant message, not streaming, voice connected).
    /// </summary>
    [ObservableProperty]
    private bool _canSpeak;

    /// <summary>
    /// Whether this is a user message.
    /// </summary>
    public bool IsUser => Role == MessageRole.User;

    /// <summary>
    /// Whether this is an assistant message.
    /// </summary>
    public bool IsAssistant => Role == MessageRole.Assistant;

    /// <summary>
    /// Whether this is a system message.
    /// </summary>
    public bool IsSystem => Role == MessageRole.System;

    /// <summary>
    /// Display name for the role.
    /// </summary>
    public string RoleDisplay => Role switch
    {
        MessageRole.User => "You",
        MessageRole.Assistant => "Assistant",
        MessageRole.System => "System",
        _ => Role.ToString()
    };

    /// <summary>
    /// Formatted timestamp.
    /// </summary>
    public string TimestampDisplay => CreatedAt.LocalDateTime.ToString("h:mm tt");

    public MessageViewModel(Message message)
        : this(message, DefaultFlushInterval)
    {
    }

    internal MessageViewModel(Message message, TimeSpan flushInterval)
    {
        Message = message;
        _flushInterval = flushInterval > TimeSpan.Zero ? flushInterval : DefaultFlushInterval;
        _contentSnapshot = message.Content;
        _contentBuilder.Append(message.Content);
    }

    /// <summary>
    /// Appends content during streaming. Tokens are buffered and flushed on a batched interval
    /// while <see cref="IsStreaming"/> is true, avoiding per-token string and record allocations.
    /// </summary>
    /// <param name="token">The token to append.</param>
    public void AppendContent(string token)
    {
        if (string.IsNullOrEmpty(token))
            return;

        if (!IsStreaming)
        {
            string updated;
            lock (_bufferGate)
            {
                _contentBuilder.Append(token);
                updated = _contentBuilder.ToString();
                _contentSnapshot = updated;
                _contentDirty = false;
                _contentNotifyPending = false;
            }

            Message = Message with { Content = updated };
            OnPropertyChanged(nameof(Content));
            return;
        }

        var flushNow = false;
        lock (_bufferGate)
        {
            _contentBuilder.Append(token);
            _contentDirty = true;
            _contentNotifyPending = true;
            flushNow = ShouldFlushNowOrArmTimerLocked();
        }

        if (flushNow)
        {
            FlushStreamingUpdates();
        }
    }

    /// <summary>
    /// Flushes any buffered streaming content and thinking snapshots to property subscribers.
    /// </summary>
    public void FlushStreamingUpdates()
    {
        FlushInternal(updateMessage: false, stopTimer: false);
    }

    /// <summary>
    /// Completes streaming cleanly, flushing all buffered tokens, updating the underlying
    /// <see cref="Message"/> (optionally adopting a persisted <paramref name="finalMessage"/>),
    /// and transitioning <see cref="IsStreaming"/> to false.
    /// </summary>
    public void CompleteStreaming(Message? finalMessage = null, int? tokenCount = null)
    {
        bool notifyContent;
        bool notifyThinking;
        bool metadataChanged = false;
        string finalContent;

        lock (_bufferGate)
        {
            DisposeTimerLocked();

            notifyThinking = _thinkingDirty || _thinkingNotifyPending;
            if (_thinkingDirty)
            {
                _thinkingSnapshot = _thinkingBuilder.ToString();
                _thinkingDirty = false;
            }
            _thinkingNotifyPending = false;

            if (finalMessage is not null)
            {
                var currentContent = _contentDirty ? _contentBuilder.ToString() : _contentSnapshot;
                notifyContent = _contentNotifyPending || !string.Equals(currentContent, finalMessage.Content, StringComparison.Ordinal);
                _contentBuilder.Clear();
                _contentBuilder.Append(finalMessage.Content);
                _contentSnapshot = finalMessage.Content;
                _contentDirty = false;
                _contentNotifyPending = false;
                finalContent = finalMessage.Content;

                metadataChanged = Message.Id != finalMessage.Id
                    || !string.Equals(Message.Model, finalMessage.Model, StringComparison.Ordinal)
                    || Message.CreatedAt != finalMessage.CreatedAt;

                Message = tokenCount.HasValue
                    ? finalMessage with { TokenCount = tokenCount }
                    : finalMessage;
            }
            else
            {
                notifyContent = _contentDirty || _contentNotifyPending;
                if (_contentDirty)
                {
                    _contentSnapshot = _contentBuilder.ToString();
                    _contentDirty = false;
                }
                _contentNotifyPending = false;
                finalContent = _contentSnapshot;

                var updated = Message;
                if (!string.Equals(updated.Content, finalContent, StringComparison.Ordinal)
                    || (tokenCount.HasValue && updated.TokenCount != tokenCount))
                {
                    Message = tokenCount.HasValue
                        ? updated with { Content = finalContent, TokenCount = tokenCount }
                        : updated with { Content = finalContent };
                }
            }
        }

        if (notifyThinking)
        {
            OnPropertyChanged(nameof(Thinking));
        }

        if (notifyContent)
        {
            OnPropertyChanged(nameof(Content));
        }

        if (metadataChanged)
        {
            OnPropertyChanged(nameof(Id));
            OnPropertyChanged(nameof(Model));
            OnPropertyChanged(nameof(CreatedAt));
            OnPropertyChanged(nameof(TimestampDisplay));
        }

        IsStreaming = false;

        if (IsAssistant && !string.IsNullOrWhiteSpace(finalContent))
        {
            CanSpeak = true;
        }
    }

    /// <summary>
    /// Finalizes the message after streaming completes.
    /// </summary>
    /// <param name="tokenCount">Optional token count.</param>
    public void FinalizeMessage(int? tokenCount = null)
    {
        CompleteStreaming(finalMessage: null, tokenCount: tokenCount);
    }

    /// <summary>
    /// Stops any pending streaming flush timer when a streaming message is discarded.
    /// </summary>
    internal void CancelStreaming()
    {
        lock (_bufferGate)
        {
            DisposeTimerLocked();
            _contentNotifyPending = false;
            _thinkingNotifyPending = false;
        }
    }

    /// <summary>
    /// Reconciles an optimistic message card in place with its persisted <see cref="Message"/>.
    /// </summary>
    internal void ReconcilePersistedMessage(Message persisted)
    {
        bool contentChanged;
        bool metadataChanged;

        lock (_bufferGate)
        {
            var currentContent = _contentDirty ? _contentBuilder.ToString() : _contentSnapshot;
            contentChanged = !string.Equals(currentContent, persisted.Content, StringComparison.Ordinal);
            if (contentChanged)
            {
                _contentBuilder.Clear();
                _contentBuilder.Append(persisted.Content);
                _contentSnapshot = persisted.Content;
                _contentDirty = false;
                _contentNotifyPending = false;
            }

            metadataChanged = Message.Id != persisted.Id
                || !string.Equals(Message.Model, persisted.Model, StringComparison.Ordinal)
                || Message.CreatedAt != persisted.CreatedAt;

            Message = persisted;
        }

        if (contentChanged)
        {
            OnPropertyChanged(nameof(Content));
        }

        if (metadataChanged)
        {
            OnPropertyChanged(nameof(Id));
            OnPropertyChanged(nameof(Model));
            OnPropertyChanged(nameof(CreatedAt));
            OnPropertyChanged(nameof(TimestampDisplay));
        }
    }

    partial void OnIsStreamingChanged(bool value)
    {
        if (!value)
        {
            FlushInternal(updateMessage: true, stopTimer: true);
        }
    }

    private bool ShouldFlushNowOrArmTimerLocked()
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastFlushTimestamp == 0)
        {
            _lastFlushTimestamp = now;
            ArmTimerLocked();
            return false;
        }

        if (Stopwatch.GetElapsedTime(_lastFlushTimestamp, now) >= _flushInterval)
        {
            _lastFlushTimestamp = now;
            DisarmTimerLocked();
            return true;
        }

        ArmTimerLocked();
        return false;
    }

    private void ArmTimerLocked()
    {
        if (_timerArmed)
            return;

        _timerArmed = true;
        if (_flushTimer is null)
        {
            _flushTimer = new Timer(OnFlushTimerElapsed, null, _flushInterval, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _flushTimer.Change(_flushInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void DisarmTimerLocked()
    {
        _timerArmed = false;
        _flushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void DisposeTimerLocked()
    {
        _timerArmed = false;
        _lastFlushTimestamp = 0;
        if (_flushTimer is not null)
        {
            _flushTimer.Dispose();
            _flushTimer = null;
        }
    }

    private void OnFlushTimerElapsed(object? state)
    {
        FlushInternal(updateMessage: false, stopTimer: false);
    }

    private void FlushInternal(bool updateMessage, bool stopTimer)
    {
        bool notifyContent;
        bool notifyThinking;
        string contentSnapshot;

        lock (_bufferGate)
        {
            if (stopTimer)
            {
                DisposeTimerLocked();
            }
            else
            {
                _timerArmed = false;
                _lastFlushTimestamp = Stopwatch.GetTimestamp();
            }

            notifyThinking = _thinkingDirty || _thinkingNotifyPending;
            if (_thinkingDirty)
            {
                _thinkingSnapshot = _thinkingBuilder.ToString();
                _thinkingDirty = false;
            }
            _thinkingNotifyPending = false;

            notifyContent = _contentDirty || _contentNotifyPending;
            if (_contentDirty)
            {
                _contentSnapshot = _contentBuilder.ToString();
                _contentDirty = false;
            }
            _contentNotifyPending = false;
            contentSnapshot = _contentSnapshot;

            if (updateMessage && !string.Equals(Message.Content, contentSnapshot, StringComparison.Ordinal))
            {
                Message = Message with { Content = contentSnapshot };
            }
        }

        if (notifyThinking)
        {
            OnPropertyChanged(nameof(Thinking));
        }

        if (notifyContent)
        {
            OnPropertyChanged(nameof(Content));
        }
    }
}
