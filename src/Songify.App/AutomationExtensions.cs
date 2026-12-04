using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Threading;

namespace Songify.App;

public static class AutomationExtensions
{
    /// <summary>
    /// Has screen readers read <paramref name="element"/> out once its new text is shown. WPF's live regions
    /// announce only when told to.
    /// </summary>
    public static void Announce(this UIElement element) => element.Dispatcher.BeginInvoke(() =>
        UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged),
        DispatcherPriority.Background);
}
