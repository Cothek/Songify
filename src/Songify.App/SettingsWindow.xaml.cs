using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Songify.App;

/// <summary>
/// Settings that are set once: sources, saving and the app. Changes are saved as they're made. Always shown with
/// ShowDialog: the Close button relies on IsCancel, which closes only a modal window.
/// </summary>
public partial class SettingsWindow : FluentWindow
{
    private const string SpotifyQuestion =
        "Songify will play each song in the Spotify app in real time, one at a time, and mute your PC's sound while it records. " +
        "A long playlist takes hours.\n\n" +
        "Keep Spotify's own volume at 100%, and turn off Crossfade and Automix in Spotify's settings.\n\n" +
        "Recording breaks Spotify's Terms of Use and could get the account banned. Use a separate free account.";

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.ConfirmSpotifyRecording = () =>
            MessageBox.Show(this, SpotifyQuestion, "Record from Spotify?", MessageBoxButton.OKCancel, MessageBoxImage.Warning)
                == MessageBoxResult.OK;
        viewModel.OutputFolderError = null; // a message from before this window opened isn't news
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

    /// <summary>A folder rejected as the window was being closed, so its message hasn't been seen.</summary>
    private bool _unseenFolderError;
    private bool _closing;

    // Rejected while closing: by the save below, or as Close took focus from the folder box (which saves it) before
    // closing: on mouse-down for a click, or when a screen reader invokes it. A rejection while still working in the
    // window was seen there.
    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.OutputFolderError))
            _unseenFolderError = ((MainViewModel)DataContext).OutputFolderError is not null
                                 && (_closing || CloseButton.IsMouseOver || CloseButton.IsKeyboardFocused);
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
        if (!_unseenFolderError) return;
        _unseenFolderError = false;
        e.Cancel = true;
        OutputFolderBox.Focus();
        OutputFolderBox.SelectAll();
    }
}
