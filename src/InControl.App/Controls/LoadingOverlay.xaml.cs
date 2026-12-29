using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using InControl.App.Services;

namespace InControl.App.Controls;

/// <summary>
/// Full-area loading overlay for page/section loading states.
/// </summary>
public sealed partial class LoadingOverlay : UserControl
{
    private Control? _previousFocus;
    private bool _obscuredDisabled;
    private bool _previousObscuredEnabled = true;

    public LoadingOverlay()
    {
        this.InitializeComponent();
    }

    #region Dependency Properties

    /// <summary>
    /// Primary loading message.
    /// </summary>
    public string Message
    {
        get => (string)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public static readonly DependencyProperty MessageProperty =
        DependencyProperty.Register(
            nameof(Message),
            typeof(string),
            typeof(LoadingOverlay),
            new PropertyMetadata("Loading...", OnMessageChanged));

    /// <summary>
    /// Secondary/detail message (optional).
    /// </summary>
    public string SecondaryText
    {
        get => (string)GetValue(SecondaryTextProperty);
        set => SetValue(SecondaryTextProperty, value);
    }

    public static readonly DependencyProperty SecondaryTextProperty =
        DependencyProperty.Register(
            nameof(SecondaryText),
            typeof(string),
            typeof(LoadingOverlay),
            new PropertyMetadata(string.Empty, OnSecondaryTextChanged));

    /// <summary>
    /// Whether the overlay is visible.
    /// </summary>
    public bool IsLoading
    {
        get => (bool)GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public static readonly DependencyProperty IsLoadingProperty =
        DependencyProperty.Register(
            nameof(IsLoading),
            typeof(bool),
            typeof(LoadingOverlay),
            new PropertyMetadata(false, OnIsLoadingChanged));

    /// <summary>
    /// Optional control whose interaction is disabled while the loading overlay is visible.
    /// </summary>
    public Control? ObscuredContent
    {
        get => (Control?)GetValue(ObscuredContentProperty);
        set => SetValue(ObscuredContentProperty, value);
    }

    public static readonly DependencyProperty ObscuredContentProperty =
        DependencyProperty.Register(
            nameof(ObscuredContent),
            typeof(Control),
            typeof(LoadingOverlay),
            new PropertyMetadata(null));

    #endregion

    #region Public Methods

    /// <summary>
    /// Show the loading overlay with a message.
    /// </summary>
    public void Show(string message = "Loading...", string? secondaryText = null)
    {
        var wasLoading = IsLoading;
        Message = message;
        SecondaryText = secondaryText ?? string.Empty;
        IsLoading = true;

        if (!wasLoading)
        {
            if (XamlRoot != null)
            {
                _previousFocus = FocusManager.GetFocusedElement(XamlRoot) as Control;
            }

            if (ObscuredContent is Control target)
            {
                _previousObscuredEnabled = target.IsEnabled;
                target.IsEnabled = false;
                _obscuredDisabled = true;
            }
        }

        var announcement = string.IsNullOrWhiteSpace(secondaryText)
            ? message
            : $"{message} {secondaryText}";
        WinUiAccessibilityAnnouncer.Resolve().Announce(
            OverlayGrid,
            announcement,
            liveSetting: AutomationLiveSetting.Polite,
            activityId: "InControl.Loading");
    }

    /// <summary>
    /// Hide the loading overlay.
    /// </summary>
    public void Hide()
    {
        IsLoading = false;

        if (_obscuredDisabled && ObscuredContent is Control target)
        {
            target.IsEnabled = _previousObscuredEnabled;
            _obscuredDisabled = false;
        }

        var previous = _previousFocus;
        _previousFocus = null;
        if (previous != null && previous.IsLoaded && previous.IsEnabled)
        {
            previous.Focus(FocusState.Programmatic);
        }
    }

    #endregion

    #region Private Methods

    private static void OnMessageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LoadingOverlay overlay)
        {
            overlay.LoadingMessage.Text = (string)e.NewValue;
        }
    }

    private static void OnSecondaryTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LoadingOverlay overlay)
        {
            var text = (string)e.NewValue;
            overlay.SecondaryMessage.Text = text;
            overlay.SecondaryMessage.Visibility = string.IsNullOrEmpty(text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
    }

    private static void OnIsLoadingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LoadingOverlay overlay)
        {
            var isLoading = (bool)e.NewValue;
            if (isLoading)
            {
                overlay.AnimateIn();
            }
            else
            {
                overlay.AnimateOut();
            }
        }
    }

    private void AnimateIn()
    {
        OverlayGrid.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
        OverlayGrid.Opacity = 0;

        var fadeIn = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };

        var storyboard = new Storyboard();
        storyboard.Children.Add(fadeIn);
        Storyboard.SetTarget(fadeIn, OverlayGrid);
        Storyboard.SetTargetProperty(fadeIn, "Opacity");
        storyboard.Begin();
    }

    private void AnimateOut()
    {
        var fadeOut = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };

        var storyboard = new Storyboard();
        storyboard.Children.Add(fadeOut);
        Storyboard.SetTarget(fadeOut, OverlayGrid);
        Storyboard.SetTargetProperty(fadeOut, "Opacity");
        storyboard.Completed += (s, e) =>
        {
            OverlayGrid.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
        };
        storyboard.Begin();
    }

    #endregion
}
