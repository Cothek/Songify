using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace Songify.App;

/// <summary>
/// Settings that are set once: sources, saving and the app. Changes are saved as they're made. Always shown with
/// ShowDialog: the Close button relies on IsCancel, which closes only a modal window.
/// </summary>
public partial class SettingsWindow : FluentWindow
{
    // The account risk first: the plain Windows box this replaced flagged it with a warning icon and sound.
    private const string SpotifyQuestion =
        "Recording breaks Spotify's Terms of Use and could get the account banned. Use a separate free account.\n\n" +
        "Songify will play each song in the Spotify app in real time, one at a time, and mute your PC's sound while it records. " +
        "A long playlist takes hours.\n\n" +
        "Keep Spotify's own volume at 100%, and turn off Crossfade and Automix in Spotify's settings.";

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.ConfirmSpotifyRecording = () => MessageWindow.Ask(this, new Question("Record from Spotify?", SpotifyQuestion, "Turn on"));
        viewModel.OutputFolderError = viewModel.RecordingFolderError = null; // a message from before this window opened isn't news
        if (!viewModel.Update.CheckNowCommand.IsRunning) viewModel.Update.CheckNowResult = null; // else it says "Checking…"
        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.Update.PropertyChanged += OnUpdateChanged;
        Closing += (_, e) => SaveTypedText(viewModel, e);
        Closed += (_, _) =>
        {
            viewModel.ConfirmSpotifyRecording = null;
            viewModel.PropertyChanged -= OnViewModelChanged;
            viewModel.Update.PropertyChanged -= OnUpdateChanged;
        };
    }

    // Screen readers announce what "Check now" found.
    private void OnUpdateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateViewModel.CheckNowResult)) CheckNowResult.Announce();
    }

    /// <summary>The box of a folder rejected as the window was being closed, so its message hasn't been seen.</summary>
    private System.Windows.Controls.TextBox? _unseenFolderError;
    private bool _closing;

    // Rejected while closing: by the save below, or as Close took focus from the folder box (which saves it) before
    // closing: on mouse-down for a click, or when a screen reader invokes it. A rejection while still working in the
    // window was seen there.
    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        var viewModel = (MainViewModel)DataContext;
        var (error, box) = e.PropertyName switch
        {
            nameof(MainViewModel.OutputFolderError) => (viewModel.OutputFolderError, OutputFolderBox),
            nameof(MainViewModel.RecordingFolderError) => (viewModel.RecordingFolderError, RecordingFolderBox),
            _ => (null, null),
        };
        if (box is null) return;
        if (error is not null && (_closing || CloseButton.IsMouseOver || CloseButton.IsKeyboardFocused)) _unseenFolderError = box;
        else if (_unseenFolderError == box) _unseenFolderError = null;
    }

    // A folder or file name still being typed is saved on leaving the box, which closing with Esc skips. If the folder
    // typed was rejected on the way out, stay open once so the message explaining it is seen.
    private void SaveTypedText(MainViewModel viewModel, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        try
        {
            (Keyboard.FocusedElement as System.Windows.Controls.TextBox)?.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        }
        finally
        {
            _closing = false;
        }
        if (_unseenFolderError is not { } box) return;
        _unseenFolderError = null;
        e.Cancel = true;
        box.Focus();
        box.SelectAll();
    }
}
