using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace Songify.App;

/// <summary>
/// Songify's own message box, styled like its other windows (WPF UI, light or dark): asks a <see cref="Question"/>
/// with a button named for what it does, or tells the user something. Synchronous (ShowDialog), so it can be asked
/// from a property setter; WPF UI's own message box is async only.
/// </summary>
public partial class MessageWindow : FluentWindow
{
    private MessageWindow(Window owner, string heading, string text, string action, bool canCancel, bool destructive)
    {
        InitializeComponent();
        Owner = owner;
        Title = Heading.Text = heading;
        MessageText.Text = text;
        ActionButton.Content = action;
        // Read out with the button that has focus, since the text itself can't take focus.
        AutomationProperties.SetHelpText(ActionButton, text);
        AutomationProperties.SetHelpText(CancelButton, text);
        var focus = ActionButton;
        if (!canCancel)
        {
            CancelButton.Visibility = Visibility.Collapsed;
            CancelButton.IsCancel = false;
            Grid.SetColumn(ActionButton, 2); // on the right, where the dialog's last button goes
            ActionButton.IsCancel = true; // Esc closes it too
        }
        else if (destructive)
        {
            // Can't be undone: shown as such, and Enter right after the key that asked doesn't go ahead.
            ActionButton.Appearance = ControlAppearance.Secondary; // Primary's accent colors would win over the style's
            ActionButton.Style = (Style)FindResource("DangerButton");
            ActionButton.IsDefault = false;
            CancelButton.IsDefault = true;
            focus = CancelButton;
        }
        Loaded += (_, _) => focus.Focus();
    }

    private void Action_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    /// <summary>Asks <paramref name="question"/> over <paramref name="owner"/>; true if the user goes ahead.</summary>
    public static bool Ask(Window owner, Question question) =>
        new MessageWindow(owner, question.Title, question.Text, question.Action, canCancel: true, question.Destructive)
            .ShowDialog() == true;

    /// <summary>Tells the user something over <paramref name="owner"/>: what happened as the heading, then why.</summary>
    public static void Tell(Window owner, string heading, string text) =>
        new MessageWindow(owner, heading, text, "OK", canCancel: false, destructive: false).ShowDialog();
}
