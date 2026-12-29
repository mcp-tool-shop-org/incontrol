using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;

namespace InControl.App.Services;

/// <summary>
/// Announces dynamic UI status changes to assistive technologies without stealing keyboard focus.
/// </summary>
public interface IAccessibilityAnnouncer
{
    /// <summary>
    /// Raises a live-region and notification announcement anchored to <paramref name="target"/>.
    /// </summary>
    void Announce(
        UIElement? target,
        string message,
        AutomationLiveSetting liveSetting = AutomationLiveSetting.Polite,
        bool assertive = false,
        string activityId = "InControl.Status");
}

/// <summary>
/// WinUI 3 UI Automation announcer using <see cref="FrameworkElementAutomationPeer"/>.
/// </summary>
public sealed class WinUiAccessibilityAnnouncer : IAccessibilityAnnouncer
{
    /// <summary>
    /// Fallback instance for XAML controls instantiated without constructor injection.
    /// </summary>
    public static IAccessibilityAnnouncer Shared { get; } = new WinUiAccessibilityAnnouncer();

    /// <inheritdoc />
    public void Announce(
        UIElement? target,
        string message,
        AutomationLiveSetting liveSetting = AutomationLiveSetting.Polite,
        bool assertive = false,
        string activityId = "InControl.Status")
    {
        if (target is null || string.IsNullOrWhiteSpace(message))
            return;

        if (target is FrameworkElement fe)
        {
            AutomationProperties.SetLiveSetting(fe, assertive ? AutomationLiveSetting.Assertive : liveSetting);
        }

        var peer = FrameworkElementAutomationPeer.FromElement(target)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(target);
        if (peer is null)
            return;

        peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

        var kind = assertive
            ? AutomationNotificationKind.ActionAborted
            : AutomationNotificationKind.Other;
        var processing = assertive
            ? AutomationNotificationProcessing.ImportantAll
            : AutomationNotificationProcessing.MostRecent;

        peer.RaiseNotificationEvent(kind, processing, message, activityId);
    }

    /// <summary>
    /// Resolves the registered <see cref="IAccessibilityAnnouncer"/> from DI, falling back to <see cref="Shared"/>.
    /// </summary>
    public static IAccessibilityAnnouncer Resolve()
    {
        try
        {
            return App.Services?.GetService(typeof(IAccessibilityAnnouncer)) as IAccessibilityAnnouncer
                ?? Shared;
        }
        catch
        {
            return Shared;
        }
    }
}
