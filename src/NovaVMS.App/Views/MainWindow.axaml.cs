using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NovaVMS.App.Models;
using NovaVMS.App.Services;
using NovaVMS.App.ViewModels;

namespace NovaVMS.App.Views;

public partial class MainWindow : Window
{
    private const double DragThreshold = 6;

    private static readonly TimeSpan ServiceShutdownTimeout = TimeSpan.FromSeconds(10);

    // Above the sum of the single shutdown timeouts; the last resort when a step blocks instead of timing out.
    private static readonly TimeSpan ShutdownDeadline = TimeSpan.FromSeconds(40);

    private Point? _dragStart;
    private ResourceNodeViewModel? _dragNode;
    private GridLength _resourceColumnWidth = new(290);
    private bool _initialized;
    private bool _shutdownStarted;
    private bool _canClose;
    private PixelPoint? _lastMousePosition;
    private readonly Stopwatch _inactivity = new();
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<IDisposable> _inputHandlers = [];

    public MainWindow()
    {
        InitializeComponent();

        // Tunnelling, because TreeViewItem handles pointer presses itself for selection.
        ResourceTree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        ResourceTree.AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel);
        ResourceTree.AddHandler(PointerReleasedEvent, OnTreePointerReleased, RoutingStrategies.Tunnel);
        // Intercept group double-clicks before the item header toggles expansion.
        ResourceTree.AddHandler(DoubleTappedEvent, OnTreeDoubleTapped, RoutingStrategies.Tunnel);
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        if (_canClose)
        {
            base.OnClosing(e);

            return;
        }

        e.Cancel = true;

        base.OnClosing(e);

        if (_shutdownStarted)
        {
            return;
        }

        _shutdownStarted = true;
        _idleTimer.Stop();

        foreach (var handler in _inputHandlers)
        {
            handler.Dispose();
        }

        _inputHandlers.Clear();

        // Releasing streams and devices can take several seconds; tell the user the application is closing.
        var progress = new BusyWindow("Shutdown_Title", "Shutdown_Message")
        {
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        progress.Show(this);

        try
        {
            // Await stops while surfaces and the dispatcher are still alive. Closing
            // the window first would race LibVLC callbacks and native window destruction.
            UnhandledExceptionLogger.IsShuttingDown = true;

            ShutdownWatchdog.Arm(ShutdownDeadline);

            var released = true;

            if (DataContext is MainWindowViewModel viewModel)
            {
                released = await viewModel.CompleteShutdownAsync();
            }

            if (released && Application.Current is App app)
            {
                released = await ReleaseServicesAsync(app);
            }

            if (!released)
            {
                // Closing the window now would destroy video surfaces under players that are still stopping,
                // and disposing the services would wait for the same connections again.
                ShutdownWatchdog.Terminate("Device connections or video players did not close in time");
            }
        }
        catch (Exception exception)
        {
            UnhandledExceptionLogger.Log("Application shutdown", exception);
        }
        finally
        {
            progress.Finish();

            _canClose = true;

            Close();
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (!_initialized && DataContext is MainWindowViewModel viewModel)
        {
            _initialized = true;

            // Video overlays and dialogs have separate input roots.
            _inputHandlers.Add(PointerMovedEvent.AddClassHandler<Window>(OnActivity, RoutingStrategies.Tunnel, true));
            _inputHandlers.Add(PointerPressedEvent.AddClassHandler<Window>(OnActivity, RoutingStrategies.Tunnel, true));
            _inputHandlers.Add(PointerWheelChangedEvent.AddClassHandler<Window>(OnActivity, RoutingStrategies.Tunnel, true));
            _inputHandlers.Add(KeyDownEvent.AddClassHandler<Window>(OnActivity, RoutingStrategies.Tunnel, true));
            _inactivity.Start();
            _idleTimer.Tick += OnIdleTick;
            _idleTimer.Start();

            viewModel.InitializeCommand.Execute(null);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.ExitRequested += (_, _) => Close();
            viewModel.Live.PropertyChanged += OnLivePropertyChanged;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainWindowViewModel { Live.IsVideoOnly: true } videoOnly)
        {
            videoOnly.Live.IsVideoOnly = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && WindowState == WindowState.FullScreen)
        {
            WindowState = WindowState.Normal;
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    private static ResourceNodeViewModel? GetNode(object? source)
    {
        return (source as StyledElement)?.DataContext as ResourceNodeViewModel;
    }

    private static bool IsTreeButton(object? source)
    {
        return (source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null;
    }

    private static async Task<bool> ReleaseServicesAsync(App app)
    {
        var disposal = app.DisposeServicesAsync();
        var finished = await Task.WhenAny(disposal, Task.Delay(ServiceShutdownTimeout));

        if (finished != disposal)
        {
            return false;
        }

        await disposal;

        return true;
    }

    private static bool IsMouseMove(RoutedEventArgs args)
    {
        return args.RoutedEvent == PointerMovedEvent && args is PointerEventArgs { Pointer.Type: PointerType.Mouse };
    }

    private void OnActivity(Window window, RoutedEventArgs args)
    {
        var mouseDistance = MeasureMouseMove(window, args);

        // A still mouse also raises moves when the content or a window under it changes, e.g. during playback.
        if (IsMouseMove(args) && mouseDistance <= 0)
        {
            return;
        }

        _inactivity.Restart();

        if (DataContext is not MainWindowViewModel model || (!model.Live.IsPaused && !model.Playback.IsPaused))
        {
            return;
        }

        // Let the button handle its own activation so a click cannot toggle pause twice.
        if ((args.RoutedEvent == PointerMovedEvent || args is KeyEventArgs { Key: Key.Enter or Key.Space })
            && args.Source is Visual source
            && (source as Button ?? source.FindAncestorOfType<Button>()) is { Command: { } command }
            && (command == model.Live.TogglePauseCommand || command == model.Playback.TogglePauseCommand))
        {
            return;
        }

        model.OnActivity(mouseDistance, keyPressed: args is KeyEventArgs);
    }

    private double MeasureMouseMove(Window window, RoutedEventArgs args)
    {
        if (!IsMouseMove(args))
        {
            return 0;
        }

        var pointer = (PointerEventArgs)args;

        // Screen coordinates, because the video overlays and dialogs are separate windows.
        var position = window.PointToScreen(pointer.GetPosition(window));
        var previous = _lastMousePosition ?? position;

        _lastMousePosition = position;

        double deltaX = position.X - previous.X;
        double deltaY = position.Y - previous.Y;

        return Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY)) / window.RenderScaling;
    }

    private void OnIdleTick(object? sender, EventArgs args)
    {
        if (DataContext is MainWindowViewModel model)
        {
            model.UpdateInactivity(_inactivity.Elapsed);
        }
    }

    private void OnLivePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LiveViewViewModel.IsVideoOnly) || sender is not LiveViewViewModel live)
        {
            return;
        }

        // The resource column has a fixed (user-resizable) width; collapse it and restore the width afterwards.
        var column = MainGrid.ColumnDefinitions[0];

        if (live.IsVideoOnly)
        {
            _resourceColumnWidth = column.Width;
            column.Width = new GridLength(0);
            MainGrid.ColumnDefinitions[1].Width = new GridLength(0);
        }
        else
        {
            column.Width = _resourceColumnWidth;
            MainGrid.ColumnDefinitions[1].Width = new GridLength(4);
        }
    }

    private async void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var settingsViewModel = viewModel.CreateSettings();

        if (settingsViewModel is null)
        {
            return;
        }

        var settingsWindow = new SettingsWindow
        {
            DataContext = settingsViewModel
        };

        await ModalDialog.ShowAsync<object?>(settingsWindow, this);
        settingsViewModel.Dispose();
    }

    private void OnTreeTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || IsTreeButton(e.Source))
        {
            return;
        }

        if (GetNode(e.Source) is ResourceGroupNodeViewModel group)
        {
            viewModel.ShowGroupCommand.Execute(group);
        }
    }

    private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsTreeButton(e.Source))
        {
            return;
        }

        // Only the chevron changes expansion when a group is clicked.
        // The single click still shows its cameras in the live view.
        if (GetNode(e.Source) is ResourceGroupNodeViewModel)
        {
            e.Handled = true;

            return;
        }

        if (DataContext is MainWindowViewModel viewModel && GetNode(e.Source) is CameraNodeViewModel)
        {
            viewModel.OpenSelectedCommand.Execute(null);
        }
    }

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsTreeButton(e.Source))
        {
            _dragStart = null;
            _dragNode = null;

            return;
        }

        if (!e.GetCurrentPoint(ResourceTree).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _dragStart = e.GetPosition(ResourceTree);
        _dragNode = GetNode(e.Source);
    }

    private void OnTreePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragStart = null;
        _dragNode = null;
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStart is not Point start || _dragNode is null || DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        if (!e.GetCurrentPoint(ResourceTree).Properties.IsLeftButtonPressed)
        {
            _dragStart = null;
            _dragNode = null;

            return;
        }

        var delta = e.GetPosition(ResourceTree) - start;

        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
        {
            return;
        }

        var cameras = viewModel.Tree.GetCameras(_dragNode);
        _dragStart = null;
        _dragNode = null;

        if (cameras.Count == 0)
        {
            return;
        }

        await DragDrop.DoDragDropAsync(e, CameraDragData.Create(cameras), DragDropEffects.Copy);
    }
}
