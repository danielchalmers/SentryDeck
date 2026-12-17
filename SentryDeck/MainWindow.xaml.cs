using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using FlyleafLib.Controls.WPF;
using Serilog;

namespace SentryDeck;

/// <summary>
/// Main WPF window.
/// Owns only view concerns: window lifecycle, Flyleaf host layout, the seek slider input plumbing, keeping the selected clip in view, and search-box focus.
/// All state, commands, and orchestration live in <see cref="MainWindowViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly HashSet<Window> _clickHookedSurfaces = [];

    // One Flyleaf host per recognized camera, plus the tile slot each camera's mini preview currently renders into (registered by the data-generated tiles as they load).
    private readonly Dictionary<string, FlyleafHost> _cameraHosts;
    private readonly Dictionary<string, ContentControl> _cameraTileSlots = [];

    private bool _isClosing;
    private bool _isReadyToClose;
    private bool _areCameraHostsInWindow;

    public MainWindow()
    {
        InitializeComponent();

        _cameraHosts = new Dictionary<string, FlyleafHost>
        {
            [CameraNames.Front] = FrontFlyleafHost,
            [CameraNames.Back] = BackFlyleafHost,
            [CameraNames.LeftRepeater] = LeftFlyleafHost,
            [CameraNames.RightRepeater] = RightFlyleafHost,
            [CameraNames.LeftPillar] = LeftPillarFlyleafHost,
            [CameraNames.RightPillar] = RightPillarFlyleafHost,
        };

        // A host that has loaded logs through Flyleaf's engine when the window closes, and that engine only starts once FFmpeg is installed, so without FFmpeg every host threw on close.
        // The hosts therefore join the window only when the player that drives them is created (see CreatePlayerController).
        FlyleafHostPool.Children.Clear();

        _viewModel = new MainWindowViewModel(CreatePlayerController);
        _viewModel.SearchBoxFocusRequested += OnSearchBoxFocusRequested;
        _viewModel.Cameras.PropertyChanged += CamerasOnPropertyChanged;

        DataContext = _viewModel;

        // Clicking a player (incl. the mini previews) switches to that camera.
        // Flyleaf renders each camera into its own native surface, so the click must be caught on the surface, not via a WPF overlay.
        foreach (var (camera, host) in _cameraHosts)
        {
            HookCameraClick(host, camera);
        }

        UpdateCameraHostLayout();

        HookSeekGesture(SeekSlider, _viewModel.Playback.BeginSeek, _viewModel.Playback.EndSeekAsync);
        KeepSelectionInView(ClipListBox);
        HighlightRowWhenDeselectIsTurnedDown(ClipListBox);
        _viewModel.Library.ResultsReplaced += (_, _) => ShowNewResults(ClipListBox);
        HookSearchEscape(SearchBox, _viewModel.Library.ClearFilterCommand, LeaveSearchBox);
        NameSearchClearButton(SearchBox);
    }

    // Only called once Flyleaf has started.
    private VideoPlayerController CreatePlayerController()
    {
        _areCameraHostsInWindow = true;
        UpdateCameraHostLayout();

        return VideoPlayerController.Create([.. _cameraHosts.Select(pair => (pair.Key, pair.Value))]);
    }

    private async void Window_ContentRendered(object sender, EventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        // A window whose constructor failed has nothing to stop, and the app closes it while shutting down because of that failure.
        if (_isReadyToClose || _viewModel is null)
        {
            return;
        }

        e.Cancel = true;

        if (_isClosing)
        {
            return;
        }

        // Closing stops a running export, so the file the user is waiting for is lost unless they choose to stay.
        if (_viewModel.Trim.IsExporting && !ConfirmCloseDuringExport())
        {
            return;
        }

        _isClosing = true;
        IsEnabled = false;

        // Let WPF finish this Closing callback before requesting the real close.
        _ = Dispatcher.InvokeAsync(CloseAfterShutdownAsync);
    }

    private bool ConfirmCloseDuringExport() =>
        MessageBox.Show(
            this,
            "An export is still being saved. Close Sentry Deck anyway?\n\nThe export will be canceled and its unfinished file deleted.",
            "Export in progress",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    private async Task CloseAfterShutdownAsync()
    {
        try
        {
            // FFmpeg runs as its own process, so it would outlive the app and leave its temporary script behind.
            await _viewModel.Trim.CancelExportAsync();
            _viewModel.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to stop playback while closing");
        }
        finally
        {
            _isReadyToClose = true;
            Close();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Date entry and checkbox navigation must never control playback or delete a clip.
        if (FilterButton.IsOpen)
        {
            if (!MainWindowViewModel.IsSearchFocusShortcut(e.Key, Keyboard.Modifiers))
                return;

            FilterButton.Close();
        }

        if (FilterButton.IsKeyboardFocusWithin && e.Key == Key.Space)
            return;

        // F1 opens the About / Help page (the conventional Help shortcut).
        if (e.Key == Key.F1)
        {
            _viewModel.ShowAboutPage = true;
            e.Handled = true;
            return;
        }

        // Escape returns from the About / Help page.
        if (e.Key == Key.Escape && _viewModel.ShowAboutPage)
        {
            _viewModel.ShowAboutPage = false;
            e.Handled = true;
            return;
        }

        // While typing in the search box, keys are text (space, digits, arrows), so don't hijack them for playback/camera shortcuts.
        // The search shortcut itself still works there, so it can re-select the query.
        if (SearchBox.IsKeyboardFocused && !MainWindowViewModel.IsSearchFocusShortcut(e.Key, Keyboard.Modifiers))
        {
            return;
        }

        // Shortcuts are handled while tunneling, before the focused control sees the key.
        // Handling them on the bubbling KeyDown let whatever button was last clicked swallow Space (clicking itself again instead of play/pause) and let buttons eat the arrow keys for focus navigation.
        // The handled decision is synchronous on purpose: WPF has finished routing by the time an awaited handler resumes.
        if (_viewModel.HandleKeyDown(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // The mouse "back" button (XButton1) returns from the About / Help page.
        if (e.ChangedButton == MouseButton.XButton1 && _viewModel.ShowAboutPage)
        {
            _viewModel.ShowAboutPage = false;
            e.Handled = true;
        }
    }

    private void ClipListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Right-click should open the context menu without switching to (and playing) the clip.
        // Marking the button-down handled suppresses the ListBox's right-click selection; the context menu still opens on button-up and targets the right-clicked item via its PlacementTarget.
        e.Handled = true;
    }

    private void ClipListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // A left-click selects a clip but leaves keyboard focus on the ListBoxItem, so Up/Down would then browse the list instead of leaving the selection alone.
        // Re-park focus on the neutral VideoContainer (same fix the camera tiles use).
        // Deferred to Input priority because the ListBox's own click handling re-takes focus after this handler; mouse-only so Tab/arrow keyboard navigation of the list still works.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => Keyboard.Focus(VideoContainer)));
    }

    /// <summary>
    /// Starts a seek gesture on every press of the seek bar and ends it on the release.
    /// </summary>
    /// <remarks>
    /// The handlers see handled events too because a press on the rail never reaches an ordinary handler: with IsMoveToPointEnabled, Slider's own class handler jumps the thumb to the press and marks it handled first.
    /// Missing that press left the gesture unstarted, so while playing the position sync put the thumb back before the release seek read it, and the click was ignored.
    /// Only the thumb captures the mouse by itself, so the bar captures it for a press anywhere else: a press released outside the bar must still end the gesture, or playback would stay held paused.
    /// </remarks>
    internal static void HookSeekGesture(Slider slider, Action beginSeek, Func<Task> endSeekAsync)
    {
        slider.AddHandler(
            PreviewMouseDownEvent,
            new MouseButtonEventHandler((_, _) =>
            {
                beginSeek();

                if (slider.Template?.FindName("PART_Track", slider) is not Track { Thumb.IsMouseOver: true })
                {
                    slider.CaptureMouse();
                }
            }),
            handledEventsToo: true);

        slider.AddHandler(
            PreviewMouseUpEvent,
            new MouseButtonEventHandler(async (_, _) =>
            {
                slider.ReleaseMouseCapture();
                await endSeekAsync();
            }),
            handledEventsToo: true);
    }

    /// <summary>
    /// Scrolls the list to every newly selected clip, including the ones Next and Previous select without a click on the row.
    /// </summary>
    /// <remarks>
    /// WPF only brings a row into view when the user picks it in the list itself, so a clip opened any other way was selected far off-screen and nothing on screen showed which clip was playing.
    /// The scroll waits for the list's next layout because after a search or a rescan the selected row's container may not exist yet.
    /// While the keyboard is in the list it moves to the new row too, or the arrow keys would carry on from the previous clip's row.
    /// </remarks>
    internal static void KeepSelectionInView(ListBox list)
    {
        list.SelectionChanged += (_, _) =>
            list.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (list.SelectedItem is not { } item)
                {
                    return;
                }

                list.ScrollIntoView(item);

                if (list.IsKeyboardFocusWithin && list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row)
                {
                    row.Focus();
                }
            });
    }

    /// <summary>
    /// Highlights a row again when the view-model turns down its deselect, as it does for the open clip's row.
    /// </summary>
    /// <remarks>
    /// WPF unhighlights the row first and only then hears, through the selection binding, that the view-model kept it, so the list ends up pointing at a row that shows as unselected.
    /// Selecting it again has to wait until the list has finished its own selection change.
    /// </remarks>
    internal static void HighlightRowWhenDeselectIsTurnedDown(ListBox list)
    {
        list.SelectionChanged += (_, _) =>
            list.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (list.SelectedIndex < 0
                    && list.SelectedItem is { } kept
                    && list.ItemContainerGenerator.ContainerFromItem(kept) is ListBoxItem { IsSelected: false } row)
                {
                    row.IsSelected = true;
                }
            });
    }

    /// <summary>
    /// Shows the start of a new search's results, or of a newly loaded library: the selected clip's row when there is one, otherwise the top of the list.
    /// </summary>
    /// <remarks>
    /// The list kept the scroll offset it had before, which lands on unrelated rows of the new results, so neither the playing clip's row nor the best matches were on screen.
    /// After picking another folder, its newest clip and that day's header sat above the view.
    /// A search that keeps the selected clip doesn't change the selection, and a newly picked folder opens with nothing selected, so <see cref="KeepSelectionInView"/> scrolls for neither.
    /// The scroll waits for the list's next layout, which builds the rows of the new results.
    /// </remarks>
    internal static void ShowNewResults(ListBox list)
    {
        list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (list.SelectedItem is { } item)
            {
                list.ScrollIntoView(item);
            }
            else
            {
                FindScrollViewer(list)?.ScrollToTop();
            }
        });
    }

    // The list's own ScrollViewer comes before any inside its rows, because the rows are laid out within it.
    private static ScrollViewer FindScrollViewer(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as ScrollViewer ?? FindScrollViewer(child)) is { } scrollViewer)
            {
                return scrollViewer;
            }
        }

        return null;
    }

    // Fires for both thumb-drag and click-then-drag (WPF raises ValueChanged on every Value mutation, whether from dragging the Thumb or from IsMoveToPointEnabled's click-to-position), and also for the one-off value jump a plain click makes.
    // A drag has already called BeginSeek by the time this fires, so its every move scrub-seeks here.
    // A press on the rail jumps the value before the gesture starts, so it issues no scrub seek: the release seek lands on it directly.
    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _viewModel.Playback.OnSeekSliderValueChanged();
    }

    private void CamerasOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        // Re-parent the hosts when the enlarged view changes, and when a new clip swaps in a different camera set (the freshly generated tiles also self-register via CameraTileSlot_Loaded, which covers containers that don't exist yet at this moment).
        if (e.PropertyName is nameof(CameraViewsViewModel.SelectedCameraView)
            or nameof(CameraViewsViewModel.CameraViewOptions))
        {
            UpdateCameraHostLayout();
        }
    }

    private void OnSearchBoxFocusRequested(object sender, EventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    /// <summary>
    /// Gives Escape in the search box its usual meaning: it clears the query, and on an empty box it leaves the box.
    /// </summary>
    /// <remarks>
    /// Every other key is text while the box has focus, so without this a keyboard user who pressed Ctrl+F had no way back to the playback shortcuts short of Tab or the mouse, and Space typed into the query instead of playing.
    /// </remarks>
    internal static void HookSearchEscape(TextBox searchBox, ICommand clearFilter, Action leaveSearch)
    {
        searchBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
            {
                return;
            }

            if (string.IsNullOrEmpty(searchBox.Text))
            {
                leaveSearch();
            }
            else
            {
                clearFilter.Execute(null);
            }

            e.Handled = true;
        };
    }

    /// <summary>
    /// Names the clear button that WPF's Fluent theme builds into the search box.
    /// </summary>
    /// <remarks>
    /// The theme ships the button without a name, so screen readers announced it only as "button".
    /// It only appears while the box has keyboard focus, so naming it then also covers a template the theme swapped in after the window loaded.
    /// </remarks>
    internal static void NameSearchClearButton(TextBox searchBox)
    {
        searchBox.GotKeyboardFocus += (_, _) =>
        {
            if (searchBox.Template?.FindName("DeleteButton", searchBox) is Button clearButton)
            {
                AutomationProperties.SetName(clearButton, "Clear search");
                clearButton.ToolTip = "Clear search (Esc)";
            }
        };
    }

    // The player is where the shortcuts work; with no clip open it isn't shown, so the clip list is the next best place for the keyboard.
    private void LeaveSearchBox()
    {
        if (!VideoContainer.Focus())
        {
            ClipListBox.Focus();
        }
    }

    // The FlyleafHost creates its native Surface window when it loads (and reuses it across reparenting), so subscribe once it exists. handledEventsToo ensures we still see the click if Flyleaf marks it handled, and the HashSet guards against re-subscribing when Loaded fires again on a reparent.
    private void HookCameraClick(FlyleafHost host, string cameraView)
    {
        host.Loaded += (_, _) =>
        {
            if (host.Surface is { } surface && _clickHookedSurfaces.Add(surface))
            {
                surface.AddHandler(
                    MouseLeftButtonUpEvent,
                    new MouseButtonEventHandler((_, e) =>
                    {
                        _viewModel.Cameras.SelectCameraViewCommand.Execute(cameraView);

                        // The click moved Win32 focus to the native Flyleaf surface, which never routes keys back into WPF, so every keyboard shortcut would go dead.
                        // Pull it back onto the video container, a neutral focusable element that consumes no shortcut keys (see its remarks in the XAML).
                        Activate();
                        Keyboard.Focus(VideoContainer);

                        e.Handled = true;
                    }),
                    handledEventsToo: true);
            }
        };
    }

    // Data-generated camera tiles register their preview slots as their containers load (and a stale registration is simply overwritten when a newer container claims the same camera).
    private void CameraTileSlot_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ContentControl slot && slot.DataContext is CameraViewOption { IsCamera: true } option)
        {
            _cameraTileSlots[option.ViewId] = slot;
            UpdateCameraHostLayout();
        }
    }

    private void UpdateCameraHostLayout()
    {
        if (PrimaryCameraHostSlot is null || !_areCameraHostsInWindow)
            return;

        var placed = new HashSet<FlyleafHost>();

        foreach (var (host, slot) in GetCameraHostLayout(_viewModel.Cameras.SelectedCameraView))
        {
            MoveHostToSlot(host, slot);
            placed.Add(host);
        }

        // Hosts with no slot in this view (the B-pillars while the classic 2x2 grid is up, any camera the current clip didn't record, and the enlarged camera's own empty tile) wait hidden in the pool so they never linger inside a stale slot.
        foreach (var host in _cameraHosts.Values)
        {
            if (!placed.Contains(host))
            {
                MoveHostToPool(host);
            }
        }

        // Force a synchronous layout pass so each moved host reaches its final bounds promptly.
        // Note: a brief flash of the reparented Flyleaf surface at its old size is a known limitation here and is accepted (eliminating it would require not reparenting the hosts at all).
        UpdateLayout();
    }

    private IEnumerable<(FlyleafHost Host, ContentControl Slot)> GetCameraHostLayout(string view)
    {
        if (view == CameraViewsViewModel.GridCameraView)
        {
            // The grid stays the classic four-camera 2x2 for now; pillar cameras are reachable through their single-camera views.
            yield return (FrontFlyleafHost, GridFrontHostSlot);
            yield return (BackFlyleafHost, GridRearHostSlot);
            yield return (LeftFlyleafHost, GridLeftHostSlot);
            yield return (RightFlyleafHost, GridRightHostSlot);
            yield break;
        }

        if (!_cameraHosts.TryGetValue(view, out var primaryHost))
        {
            yield break;
        }

        yield return (primaryHost, PrimaryCameraHostSlot);

        // Every other camera of this clip previews inside its own selector tile; the enlarged camera's tile stays empty behind its "this is the main view" icon.
        foreach (var option in _viewModel.Cameras.CameraViewOptions)
        {
            if (option.IsCamera
                && option.ViewId != view
                && _cameraHosts.TryGetValue(option.ViewId, out var host)
                && _cameraTileSlots.TryGetValue(option.ViewId, out var slot))
            {
                yield return (host, slot);
            }
        }
    }

    private void MoveHostToPool(FlyleafHost host)
    {
        if (ReferenceEquals(host.Parent, FlyleafHostPool))
            return;

        RemoveHostFromParent(host);
        FlyleafHostPool.Children.Add(host);
    }

    private static void MoveHostToSlot(FlyleafHost host, ContentControl slot)
    {
        if (ReferenceEquals(slot.Content, host))
            return;

        RemoveHostFromParent(host);
        slot.Content = host;
    }

    private static void RemoveHostFromParent(FlyleafHost host)
    {
        switch (host.Parent)
        {
            case ContentControl contentControl when ReferenceEquals(contentControl.Content, host):
                contentControl.Content = null;
                break;

            case Panel panel:
                panel.Children.Remove(host);
                break;

            case Decorator decorator when ReferenceEquals(decorator.Child, host):
                decorator.Child = null;
                break;
        }
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        if (e.Uri is null)
        {
            return;
        }

        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
        {
            UseShellExecute = true,
        });

        e.Handled = true;
    }
}
