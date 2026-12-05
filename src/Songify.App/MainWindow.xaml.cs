using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Songify.Core.Models;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Songify.App;

public partial class MainWindow : FluentWindow
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.EditRequested += editor => new EditSongWindow(editor) { Owner = this }.ShowDialog();
        viewModel.LevelVolumeRequested += ShowLevelVolume;
        viewModel.SettingsRequested += () => new SettingsWindow(viewModel) { Owner = this }.ShowDialog();
        viewModel.Confirm = question =>
            MessageBox.Show(this, question, "Redo songs", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
        viewModel.ShowProblem = message => MessageBox.Show(this, message, "Redo songs", MessageBoxButton.OK, MessageBoxImage.Warning);
        var handle = new WindowInteropHelper(this).EnsureHandle();
        viewModel.Recycle = path => RecycleBin.Send(path, handle);
        Closing += StopLevellingFirst;
        viewModel.Update.PropertyChanged += OnUpdateChanged;
        viewModel.Playlists.CollectionChanged += OnPlaylistsChanged;
        Loaded += (_, _) =>
        {
            if (ViewModel.Update.IsVisible) AnnounceUpdate(); // e.g. "didn't start", set before this window existed
        };
    }

    // Screen readers announce the update bar's message when the stage changes (not on every percent), and keyboard
    // focus moves from the "Update" button, which disappears, to Cancel.
    private void OnUpdateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateViewModel.Stage)) AnnounceUpdate();
    }

    private void AnnounceUpdate()
    {
        UpdateMessage.Announce();
        Dispatcher.BeginInvoke(() =>
        {
            if (ViewModel.Update.Stage == UpdateStage.Downloading) CancelUpdateButton.Focus();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    /// <summary>One "Level volume" window at a time; not modal, so songs keep saving and the list stays usable.</summary>
    private void ShowLevelVolume(LevelVolumeViewModel viewModel)
    {
        if (OwnedWindows.OfType<LevelVolumeWindow>().FirstOrDefault() is { } open)
        {
            open.Activate();
            return;
        }
        new LevelVolumeWindow(viewModel) { Owner = this }.Show();
    }

    /// <summary>
    /// Closing this window exits Songify, which would cut a levelling run off between moving an original to the
    /// Recycle Bin and putting the levelled file in its place. Stop the run first, then close.
    /// </summary>
    private void StopLevellingFirst(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (OwnedWindows.OfType<LevelVolumeWindow>().FirstOrDefault(w => w.IsBusy) is not { } levelling) return;
        e.Cancel = true;
        if (!_closeAfterLevelling)
        {
            _closeAfterLevelling = true;
            levelling.ViewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(LevelVolumeViewModel.IsRunning) && !levelling.ViewModel.IsRunning) Close();
            };
        }
        levelling.ViewModel.StopCommand.Execute(null);
    }

    private bool _closeAfterLevelling;

    private void TrackRow_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGridRow { Item: TrackRecord track }) Edit(track);
    }

    // F2 edits, as it renames in Explorer.
    private void TrackGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F2 || TrackGrid.SelectedItem is not TrackRecord track) return;
        e.Handled = true;
        Edit(track);
    }

    private void Edit(TrackRecord track)
    {
        if (ViewModel.EditSongCommand.CanExecute(track)) ViewModel.EditSongCommand.Execute(track);
    }

    // Tab lands on the grid itself, which shows no focus. Move focus to a cell so the row's focus border shows.
    private void TrackGrid_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ReferenceEquals(e.NewFocus, TrackGrid) || TrackGrid.Items.Count == 0) return;
        var item = TrackGrid.SelectedItem ?? TrackGrid.Items[0];
        TrackGrid.ScrollIntoView(item);
        TrackGrid.UpdateLayout(); // realize the row if it was virtualized away
        if (TrackGrid.Columns[0].GetCellContent(item)?.Parent is DataGridCell cell) cell.Focus();
    }

    // Delete removes the selected playlist ("All songs" can't be removed).
    private void PlaylistList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || sender is not ListBox { SelectedItem: PlaylistItem playlist }) return;
        e.Handled = true;
        ViewModel.RemovePlaylistCommand.Execute(playlist);
    }

    // Adding a playlist hides the link box and removing one takes its row away; either way focus would fall back to
    // the window or the sidebar's scroller. Put it on the selected row (the new playlist, or what was selected after the
    // removal), unless focus is outside the playlists (× is clicked without taking focus from the song list).
    private void OnPlaylistsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            // A collapsed link box or a removed row can keep focus until it's moved; the window has it when none does.
            var focusLost = Keyboard.FocusedElement is not System.Windows.UIElement { IsVisible: true }
                            || ReferenceEquals(Keyboard.FocusedElement, this);
            if ((focusLost || PlaylistPanel.IsKeyboardFocusWithin)
                && PlaylistList.ItemContainerGenerator.ContainerFromItem(ViewModel.SelectedPlaylist) is ListBoxItem row)
                row.Focus();
        }, System.Windows.Threading.DispatcherPriority.ContextIdle);

    // Escape closes the link box and goes back to the button that opened it. With no playlists yet the box stays open.
    private void PlaylistInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !ViewModel.IsAddingPlaylist || ViewModel.HasNoPlaylists) return;
        e.Handled = true;
        ViewModel.CancelAddingPlaylistCommand.Execute(null);
        Dispatcher.BeginInvoke(() => AddPlaylistButton.Focus(), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    // "Add playlist" shows the link box: type straight into it.
    private void PlaylistInputPanel_IsVisibleChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && ViewModel.IsAddingPlaylist)
            Dispatcher.BeginInvoke(() => PlaylistInput.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    // DataGrid.SelectedItems isn't bindable; mirror it into the view model.
    private void TrackGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.SelectedTracks = TrackGrid.SelectedItems.OfType<TrackRecord>().ToList();
}
