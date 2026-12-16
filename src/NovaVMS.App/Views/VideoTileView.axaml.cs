using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NovaVMS.App.Models;
using NovaVMS.App.ViewModels;

namespace NovaVMS.App.Views;

/// <summary>
/// Live view tile: a click selects it, a double-click maximizes it or restores the split,
/// and cameras dragged from the resource tree can be dropped onto it.
/// </summary>
public partial class VideoTileView : UserControl
{
    // Below this width the AI button shows only its icon.
    private const double CompactControlsWidth = 400;

    private static readonly TimeSpan DefaultDoubleClickTime = TimeSpan.FromMilliseconds(500);
    private static readonly Size DefaultDoubleClickSize = new(4, 4);

    // Double-clicks are detected here rather than with DoubleTapped: selecting the tile on the first
    // click re-lays out the overlay window, which resets Avalonia's own click counting.
    private ulong? _lastPressTimestamp;

    private PixelPoint _lastPressPosition;
    private IPointer? _lastPointer;
    private (IPointer Pointer, Point Start, Rect Picture)? _zoomDrag;
    private VideoTileViewModel? _tile;
    private Window? _overlayWindow;
    private Window? _ownerWindow;
    private bool _overlayUpdateQueued;

    public VideoTileView()
    {
        InitializeComponent();
        VideoHost.Children.Remove(VideoOverlay);

        VideoOverlay.PointerMoved += OnZoomMoved;
        VideoOverlay.PointerReleased += OnZoomReleased;
        VideoOverlay.PointerCaptureLost += OnZoomCaptureLost;
        VideoOverlay.SizeChanged += OnVideoOverlaySizeChanged;

        // The header belongs to the owner window; video input is captured at the overlay window root.
        HeaderButton.AddHandler(PointerPressedEvent, OnTilePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);

        foreach (var dropTarget in new Control[] { VideoOverlay, HeaderButton })
        {
            dropTarget.AddHandler(DragDrop.DragOverEvent, OnDragOver);
            dropTarget.AddHandler(DragDrop.DropEvent, OnDrop);
        }

        foreach (var video in new[] { Video, SecondaryVideo })
        {
            video.AttachedToVisualTree += OnVideoAttached;
            video.DetachedFromVisualTree += OnVideoDetached;
        }

        VideoHost.SizeChanged += (_, _) => UpdateOverlayWindow();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (!ReferenceEquals(_tile, DataContext))
        {
            CancelZoomDrag();
            ResetDoubleClick();
        }

        if (_tile is not null)
        {
            _tile.PropertyChanged -= OnTilePropertyChanged;
        }

        _tile = DataContext as VideoTileViewModel;

        if (_tile is not null)
        {
            _tile.PropertyChanged += OnTilePropertyChanged;
        }

        // The overlay is hosted in a separate window, so it does not inherit the data context.
        VideoOverlay.DataContext = DataContext;

        UpdateFilteredImage();

        UpdateOverlayWindow();

        if (AreVideosAttached())
        {
            NotifyViewReadyAfterLayout();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        _ownerWindow = owner;

        owner.LayoutUpdated += OnOwnerLayoutUpdated;
        owner.PositionChanged += OnOwnerPositionChanged;
        owner.PropertyChanged += OnOwnerPropertyChanged;
        // Descendants attach after this override; cached bounds may already be non-zero
        // when a tab is reattached. Wait until VideoHost has its own visual root.
        Dispatcher.UIThread.Post(RestoreOverlayWindow, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ResetDoubleClick();

        if (_ownerWindow is { } owner)
        {
            owner.LayoutUpdated -= OnOwnerLayoutUpdated;
            owner.PositionChanged -= OnOwnerPositionChanged;
            owner.PropertyChanged -= OnOwnerPropertyChanged;
        }

        CloseOverlayWindow();

        _ownerWindow = null;

        base.OnDetachedFromVisualTree(e);
    }

    private static void ReleaseClickCapture(IPointer pointer, Control surface)
    {
        // Avalonia implicitly captures the mouse on press, even for a handled event.
        // A hidden overlay can keep receiving other cameras' clicks if release is lost.
        // Only a zoom drag needs capture beyond the press.
        if (pointer.Type == PointerType.Mouse && pointer.Captured is Visual target
            && (target == surface || surface.IsVisualAncestorOf(target)))
        {
            pointer.Capture(null);
        }
    }

    private void OnTilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoTileViewModel.ZoomFrame))
        {
            UpdateFilteredImage();
        }

        if (e.PropertyName == nameof(VideoTileViewModel.CanZoom) && _tile?.CanZoom == false)
        {
            CancelZoomDrag();
        }

        if (e.PropertyName == nameof(VideoTileViewModel.IsVisibleInGrid))
        {
            UpdateOverlayWindow();
        }

        if (e.PropertyName == nameof(VideoTileViewModel.IsPrimaryPlayerActive))
        {
            UpdateSurfaceOrder();
        }
    }

    private void UpdateFilteredImage()
    {
        FilteredImage.Source = _tile?.ZoomFrame;
        FilteredSurface.IsVisible = FilteredImage.Source is not null;

        if (_tile?.ZoomFrame is null)
        {
            return;
        }

        var picture = _tile.GetPictureBounds(VideoOverlay.Bounds.Size);

        FilteredImage.Width = picture.Width;
        FilteredImage.Height = picture.Height;
        // The same bitmap is rewritten for every frame.
        FilteredImage.InvalidateVisual();
    }

    private void UpdateSurfaceOrder()
    {
        if (!OperatingSystem.IsWindows() || _tile is not { IsVisibleInGrid: true } tile)
        {
            return;
        }

        NativeVideoSurfaceOrder.ShowInFront(
            tile.IsPrimaryPlayerActive ? Video.SurfaceHandle : SecondaryVideo.SurfaceHandle,
            tile.IsPrimaryPlayerActive ? SecondaryVideo.SurfaceHandle : Video.SurfaceHandle);
    }

    private void RestoreOverlayWindow()
    {
        if (_ownerWindow is not { } owner || !this.IsAttachedToVisualTree()
            || owner.WindowState == WindowState.Minimized
            || owner.GetValue(ModalDialog.DepthProperty) > 0)
        {
            return;
        }

        if (_overlayWindow is not null)
        {
            UpdateOverlayWindow();

            return;
        }

        _overlayWindow = new VideoOverlayWindow
        {
            SystemDecorations = SystemDecorations.None,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.Manual,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            ShowInTaskbar = false,
            CanResize = false,
            Focusable = true,
            Content = VideoOverlay
        };

        // Capture input at the window root, including presses whose hit-test target is the
        // window itself rather than VideoOverlay (for example during a layout update).
        _overlayWindow.AddHandler(PointerPressedEvent, OnTilePointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);

        _overlayWindow.PositionChanged += OnOverlayPositionChanged;
        _overlayWindow.SizeChanged += OnOverlaySizeChanged;

        UpdateOverlayWindow();
    }

    private void OnOverlayPositionChanged(object? sender, PixelPointEventArgs e)
    {
        QueueOverlayUpdate();
    }

    private void OnOverlaySizeChanged(object? sender, SizeChangedEventArgs e)
    {
        QueueOverlayUpdate();
    }

    private void QueueOverlayUpdate()
    {
        if (_overlayUpdateQueued)
        {
            return;
        }

        _overlayUpdateQueued = true;

        // Native moves/resizes can arrive outside the owner's layout pass. Finish the current
        // notification before correcting geometry, including changes made by our own update.
        Dispatcher.UIThread.Post(() =>
        {
            _overlayUpdateQueued = false;

            UpdateOverlayWindow();
        }, DispatcherPriority.Loaded);
    }

    private void CloseOverlayWindow()
    {
        CancelZoomDrag();
        var overlay = _overlayWindow;
        _overlayWindow = null;

        if (overlay is not null)
        {
            overlay.RemoveHandler(PointerPressedEvent, OnTilePointerPressed);

            overlay.PositionChanged -= OnOverlayPositionChanged;
            overlay.SizeChanged -= OnOverlaySizeChanged;

            overlay.Content = null;

            overlay.Close();
        }
    }

    private void OnOwnerLayoutUpdated(object? sender, EventArgs e)
    {
        if (_ownerWindow?.GetValue(ModalDialog.DepthProperty) == 0)
        {
            UpdateSurfaceOrder();
        }

        UpdateOverlayWindow();
    }

    private void OnOwnerPositionChanged(object? sender, PixelPointEventArgs e)
    {
        UpdateOverlayWindow();
    }

    private void OnOwnerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ModalDialog.DepthProperty)
        {
            ResetDoubleClick();

            if (_ownerWindow?.GetValue(ModalDialog.DepthProperty) > 0)
            {
                CloseOverlayWindow();
            }
            else
            {
                Dispatcher.UIThread.Post(RestoreOverlayWindow, DispatcherPriority.Loaded);
            }

            return;
        }

        if (e.Property == Window.WindowStateProperty)
        {
            if (_ownerWindow?.WindowState == WindowState.Minimized)
            {
                ResetDoubleClick();
                CloseOverlayWindow();
            }
            else
            {
                // Recreate the owned input window after the native owner has finished restoring.
                Dispatcher.UIThread.Post(RestoreOverlayWindow, DispatcherPriority.Loaded);
            }

            return;
        }

        if (e.Property == IsVisibleProperty || e.Property == OpacityProperty)
        {
            UpdateOverlayWindow();
        }
    }

    private void UpdateOverlayWindow()
    {
        if (_overlayWindow is not { } overlay || _ownerWindow is not { } owner)
        {
            return;
        }

        if (!this.IsAttachedToVisualTree() || !VideoHost.IsAttachedToVisualTree()
            || !ReferenceEquals(TopLevel.GetTopLevel(VideoHost), owner)
            || !IsEffectivelyVisible || _tile?.IsVisibleInGrid == false
            || owner.GetValue(ModalDialog.DepthProperty) > 0
            || !owner.IsVisible || owner.WindowState == WindowState.Minimized
            || VideoHost.Bounds.Width <= 0 || VideoHost.Bounds.Height <= 0)
        {
            if (overlay.IsVisible)
            {
                CancelZoomDrag();
                ResetDoubleClick();
                overlay.Hide();
            }

            return;
        }

        // Set the full tile bounds before the first Show. Keep this same window mapped across
        // SUB/MAIN handovers instead of letting each VideoView open a SizeToContent window.
        var size = VideoHost.Bounds.Size;
        var position = VideoHost.PointToScreen(default);

        // Compare the actual window geometry: Windows can move/resize an owned window
        // independently. A cache of our last request can leave input over the wrong camera.
        // Avoid redundant native moves, which can disrupt a click already in progress.
        if (overlay.Width != size.Width)
        {
            overlay.Width = size.Width;
        }

        if (overlay.Height != size.Height)
        {
            overlay.Height = size.Height;
        }

        overlay.Opacity = owner.Opacity;

        if (position != overlay.Position)
        {
            overlay.Position = position;
        }

        if (!overlay.IsVisible)
        {
            overlay.Show(owner);
        }

        _tile?.SetVideoSize(size.Width * owner.RenderScaling, size.Height * owner.RenderScaling);
    }

    private void OnVideoAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        NotifyViewReadyAfterLayout();
    }

    private void OnVideoDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is VideoTileViewModel tile)
        {
            tile.SetViewReady(false);
        }
    }

    // The native surface is created while the video view attaches; the notification is deferred
    // until layout has finished so the player is guaranteed to have its window handle.
    private void NotifyViewReadyAfterLayout()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (AreVideosAttached() && DataContext is VideoTileViewModel tile)
            {
                UpdateSurfaceOrder();
                tile.SetViewReady(true);
            }
        }, DispatcherPriority.Background);
    }

    private bool AreVideosAttached()
    {
        return Video.IsAttachedToVisualTree() && SecondaryVideo.IsAttachedToVisualTree();
    }

    private void OnTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not VideoTileViewModel tile || sender is not Control surface)
        {
            return;
        }

        if (e.Source is Visual source && ZoomControls.IsVisualAncestorOf(source))
        {
            ResetDoubleClick();

            return;
        }

        var kind = e.GetCurrentPoint(null).Properties.PointerUpdateKind;

        if (kind != PointerUpdateKind.LeftButtonPressed)
        {
            ResetDoubleClick();

            if (sender == _overlayWindow && tile.CanZoom && kind == PointerUpdateKind.RightButtonPressed)
            {
                if (_zoomDrag is not null)
                {
                    CancelZoomDrag();
                }
                else
                {
                    tile.ResetZoomCommand.Execute(null);
                }

                e.Handled = true;
            }

            return;
        }

        var topLevel = TopLevel.GetTopLevel(surface);
        var doubleClickTime = topLevel?.PlatformSettings?.GetDoubleTapTime(e.Pointer.Type) ?? DefaultDoubleClickTime;
        var doubleClickSize = topLevel?.PlatformSettings?.GetDoubleTapSize(e.Pointer.Type) ?? DefaultDoubleClickSize;
        var scaling = topLevel?.RenderScaling ?? 1;
        var position = surface.PointToScreen(e.GetPosition(surface));
        // Avalonia's count spans windows and can continue with 3, 4, ... after a double-click.
        // Pair presses ourselves in screen coordinates so moving/resizing an overlay does not
        // lose a double-click or immediately undo the previous maximize.
        var isDoubleClick = _lastPressTimestamp is ulong last && e.Timestamp >= last
            && e.Timestamp - last <= (ulong)doubleClickTime.TotalMilliseconds
            && ReferenceEquals(_lastPointer, e.Pointer)
            && Math.Abs((double)position.X - _lastPressPosition.X) <= doubleClickSize.Width * scaling / 2
            && Math.Abs((double)position.Y - _lastPressPosition.Y) <= doubleClickSize.Height * scaling / 2;

        if (isDoubleClick)
        {
            // A third quick click starts a new double-click instead of toggling again.
            ResetDoubleClick();
            ReleaseClickCapture(e.Pointer, surface);
            surface.Focus();
            tile.ToggleMaximizeCommand.Execute(null);
        }
        else
        {
            _lastPressTimestamp = e.Timestamp;
            _lastPressPosition = position;
            _lastPointer = e.Pointer;

            tile.SelectCommand.Execute(null);

            if (sender == _overlayWindow && tile.CanZoom && e.Pointer.Type == PointerType.Mouse)
            {
                var start = e.GetPosition(VideoOverlay);
                var picture = tile.GetPictureBounds(VideoOverlay.Bounds.Size);

                if (picture.Contains(start))
                {
                    _zoomDrag = (e.Pointer, start, picture);
                    e.Pointer.Capture(VideoOverlay);
                    e.Handled = true;

                    return;
                }
            }

            ReleaseClickCapture(e.Pointer, surface);
        }

        e.Handled = true;
    }

    private void OnZoomMoved(object? sender, PointerEventArgs e)
    {
        if (_zoomDrag is not { } drag || e.Pointer != drag.Pointer)
        {
            return;
        }

        var selection = VideoZoom.SelectionBounds(drag.Picture, drag.Start, e.GetPosition(VideoOverlay));

        ZoomSelection.IsVisible = selection != default;

        if (ZoomSelection.IsVisible)
        {
            ResetDoubleClick();

            Canvas.SetLeft(ZoomSelection, selection.X);
            Canvas.SetTop(ZoomSelection, selection.Y);
            ZoomSelection.Width = selection.Width;
            ZoomSelection.Height = selection.Height;
        }
    }

    private void OnZoomReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_zoomDrag is not { } drag || e.Pointer != drag.Pointer || e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        var selection = VideoZoom.SelectionBounds(drag.Picture, drag.Start, e.GetPosition(VideoOverlay));

        CancelZoomDrag();

        if (selection != default)
        {
            ResetDoubleClick();
            _tile?.ZoomTo(drag.Picture, selection);
        }
    }

    private void CancelZoomDrag()
    {
        if (_zoomDrag is not { } drag)
        {
            return;
        }

        _zoomDrag = null;
        ZoomSelection.IsVisible = false;

        if (drag.Pointer.Captured == VideoOverlay)
        {
            drag.Pointer.Capture(null);
        }
    }

    private void OnZoomCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CancelZoomDrag();
    }

    private void OnVideoOverlaySizeChanged(object? sender, SizeChangedEventArgs e)
    {
        CancelZoomDrag();
        ZoomControls.Classes.Set("compact", e.NewSize.Width < CompactControlsWidth);
    }

    private void ResetDoubleClick()
    {
        _lastPressTimestamp = null;
        _lastPointer = null;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DataContext is VideoTileViewModel { CanAcceptDrop: true } && CameraDragData.Contains(e.DataTransfer)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not VideoTileViewModel tile)
        {
            return;
        }

        var cameras = CameraDragData.Read(e.DataTransfer);

        tile.AcceptDrop(cameras);

        e.Handled = true;
    }
}
