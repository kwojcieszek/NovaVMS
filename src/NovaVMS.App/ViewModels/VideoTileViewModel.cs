using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using NovaVMS.App.Models;
using NovaVMS.App.Services;
using NovaVMS.Core.Exceptions;
using NovaVMS.Core.Models;
using NovaVMS.Presentation.Localization;
using NovaVMS.Presentation.ViewModels;

namespace NovaVMS.App.ViewModels;

/// <summary>
/// Single live view tile with automatic reconnection.
/// </summary>
public sealed partial class VideoTileViewModel : ViewModelBase, IDisposable
{
    private const double ZoomStep = 1.25;

    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SurfaceHandoverDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan SurfaceHandoverTimeout = TimeSpan.FromSeconds(2);

    private readonly AsyncWorkQueue _operations = new();
    private readonly List<Task> _openings = new();
    private int _streamVersion;
    private int _switchVersion;
    private Task? _disposal;
    private readonly LibVLC _libVlc;
    private readonly ITileHost _host;
    private readonly MediaPlayer _primaryPlayer;
    private readonly MediaPlayer _secondaryPlayer;
    private readonly DispatcherTimer _reconnectTimer;
    private readonly DispatcherTimer _progressTimer;
    private readonly DispatcherTimer _switchTimer;
    private readonly DispatcherTimer _hiddenTimer;

    // Player shown in the tile; the other one opens the next stream during a seamless switch.
    private MediaPlayer _player;

    private MediaPlayer? _nativePlayer;
    private ZoomRenderer? _zoomRenderer;
    private ZoomEffect _zoomEffect;
    private ZoomEffect _resumeZoomEffect;
    private bool _isStartingZoomRenderer;
    private bool _isReadingVideoSize;

    // Picture size of the current player, sampled on the VLC queue so the UI thread never blocks on it.
    private PixelSize _videoSize;

    private PixelSize _trackSize;
    private PixelSize _zoomTrackSize;

    // Last values sent to each player. Unchanged values are not queued again on every progress tick.
    private readonly ConditionalWeakTable<MediaPlayer, PlayerDisplayState> _displayStates = new();

    private VideoMedia? _switchMedia;
    private TilePlayRequest? _switchRequest;
    private long _switchStartedAt;
    private MediaPlayer? _retiringPlayer;
    private VideoMedia? _retiringMedia;
    private TilePlayRequest? _retiringRequest;
    private long _handoverStartedAt;
    private int _handoverDisplayedFrames;
    private bool _isAspectRatioReported;
    private bool _checkingProgress;
    private bool _checkingSwitch;
    private readonly VideoDisplayGeometry _displayGeometry = new();

    // Keep the original selection so resizing can add or remove context without losing the target.
    private VideoZoom _zoom = VideoZoom.FullFrame;

    private Point _zoomCenter;
    private long _lastFrameAt;
    private int _lastDisplayedFrames;
    private bool _softwareFallback;
    private VideoMedia? _media;
    private TilePlayRequest? _request;
    private bool _isDisposed;
    private bool _isViewReady;
    private bool _isStartPending;

    [ObservableProperty]
    private string _header;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(HeaderTip))]
    [NotifyPropertyChangedFor(nameof(OverlayText))]
    [NotifyPropertyChangedFor(nameof(IsOverlayTextVisible))]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    [NotifyPropertyChangedFor(nameof(IsVideoCovered))]
    [NotifyPropertyChangedFor(nameof(CanZoom))]
    private TileStatus _status = TileStatus.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanZoom))]
    [NotifyPropertyChangedFor(nameof(HeaderTip))]
    private bool _isZoomEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayText))]
    private string _statusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayText))]
    [NotifyPropertyChangedFor(nameof(HeaderTip))]
    private string? _errorDetails;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isAudioEnabled;

    [ObservableProperty]
    private bool _isVisibleInGrid = true;

    [ObservableProperty]
    private bool _showTitle = true;

    [ObservableProperty]
    private bool _isAiLoading;

    [ObservableProperty]
    private bool _isAiUnavailable;

    /// <summary>
    /// Proportions given to the player: the tile's own shape when pictures are stretched,
    /// otherwise the camera's proportions kept across stream switches.
    /// </summary>
    private string? DisplayAspectRatio => _host.StretchVideo && VideoWidth >= 1 && VideoHeight >= 1
        ? VideoDisplayGeometry.FromDimensions((uint)Math.Round(VideoWidth), (uint)Math.Round(VideoHeight))
        : _displayGeometry.AspectRatio;

    private MediaPlayer InactivePlayer => ReferenceEquals(_player, _primaryPlayer) ? _secondaryPlayer : _primaryPlayer;

    public Task Disposal => _disposal ?? Task.CompletedTask;

    public int Index { get; }

    public double VideoHeight { get; private set; }

    public double VideoWidth { get; private set; }

    /// <summary>
    /// A hidden tile keeps its stream for this time, so restoring the split or returning to the page is instant;
    /// after that the connection is released and reopened when the tile is shown again.
    /// </summary>
    public TimeSpan HiddenStreamTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public int Number => Index + 1;

    /// <summary>
    /// Players shown by the two video views of the tile. Cleared before the players are disposed, so the
    /// views detach from live native players instead of released ones.
    /// </summary>
    public MediaPlayer? PrimaryPlayer { get; private set; }

    public MediaPlayer? SecondaryPlayer { get; private set; }

    public bool IsPrimaryPlayerActive => ReferenceEquals(_nativePlayer ?? _player, _primaryPlayer);

    public bool IsPrimaryViewVisible => IsVisibleInGrid
        && (OperatingSystem.IsWindows() || ReferenceEquals(_player, _primaryPlayer) || ReferenceEquals(_retiringPlayer, _primaryPlayer));

    public bool IsSecondaryViewVisible => IsVisibleInGrid
        && (OperatingSystem.IsWindows() || ReferenceEquals(_player, _secondaryPlayer) || ReferenceEquals(_retiringPlayer, _secondaryPlayer));

    public CameraReference? Camera { get; private set; }

    public string? CameraName { get; private set; }

    public bool HasCamera => Camera is not null;

    public string? HeaderTip => ErrorDetails ?? (CanZoom ? Localizer.Text("Tile_ZoomTip") : null);

    public bool CanZoom => IsZoomEnabled && !IsVideoCovered;

    public bool IsZoomed => _zoom != VideoZoom.FullFrame;

    public bool IsLaplacian => _zoomEffect == ZoomEffect.Laplacian;

    public bool IsUnsharpMask => _zoomEffect == ZoomEffect.UnsharpMask;

    public bool IsThreshold => _zoomEffect == ZoomEffect.Threshold;

    public bool IsFsrcnn => _zoomEffect == ZoomEffect.Fsrcnn;

    public bool HasError => Status == TileStatus.Error;

    public bool IsLoading => Status == TileStatus.Connecting;

    // Native players stop asynchronously and can retain the previous camera's last frame.
    public bool IsVideoCovered => Status != TileStatus.Playing;

    public StreamType? ActiveStreamType => (_switchRequest ?? _request)?.StreamType;

    /// <summary>
    /// Text drawn over the video area while no picture is shown.
    /// </summary>
    public string OverlayText
    {
        get
        {
            switch (Status)
            {
                case TileStatus.Connecting:
                    {
                        return string.Empty;
                    }
                case TileStatus.Error:
                    {
                        return $"{ErrorDetails}\n{StatusText}";
                    }
                default:
                    {
                        return string.Empty;
                    }
            }
        }
    }

    public bool IsOverlayTextVisible => Status == TileStatus.Error;

    public bool CanAcceptDrop => _host.CanDropCameras;

    internal int PlayRequestVersion { get; private set; }

    internal WriteableBitmap? ZoomFrame { get; private set; }

    public VideoTileViewModel(LibVLC libVlc, int index, ITileHost host)
    {
        _libVlc = libVlc;
        _host = host;
        Index = index;

        _primaryPlayer = CreatePlayer(libVlc);
        _secondaryPlayer = CreatePlayer(libVlc);
        _player = _primaryPlayer;
        PrimaryPlayer = _primaryPlayer;
        SecondaryPlayer = _secondaryPlayer;

        _reconnectTimer = new DispatcherTimer
        {
            Interval = ReconnectDelay
        };

        _reconnectTimer.Tick += OnReconnectTick;

        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        _progressTimer.Tick += OnProgressTick;

        _switchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };

        _switchTimer.Tick += OnSwitchTick;

        _hiddenTimer = new DispatcherTimer();

        _hiddenTimer.Tick += OnHiddenTick;
        Localizer.Instance.LanguageChanged += OnLanguageChanged;

        _header = Number.ToString();
    }

    /// <summary>
    /// Size of the video area in physical pixels, reported by the view after layout.
    /// </summary>
    public void SetVideoSize(double width, double height)
    {
        if (_isDisposed || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
        {
            return;
        }

        var heightChanged = Math.Abs(VideoHeight - height) >= 0.5;

        if (!heightChanged && Math.Abs(VideoWidth - width) < 0.5)
        {
            return;
        }

        VideoWidth = width;
        VideoHeight = height;

        if (heightChanged)
        {
            _host.ReportVideoHeight(this);
        }

        // A stretched picture follows the tile's shape.
        if (_host.StretchVideo)
        {
            ApplyDisplayAspectRatio();
        }
        else if (IsZoomed && _media is not null)
        {
            RestoreZoom();
        }
    }

    /// <summary>
    /// Applies the current proportions mode to the shown picture, e.g. after the setting changed.
    /// </summary>
    public void ApplyDisplayAspectRatio()
    {
        if (_isDisposed || _media is null)
        {
            return;
        }

        SetAspectRatio(_player, DisplayAspectRatio);

        // Playing may precede the first video track. The progress tick retries once its size is known.
        RestoreZoom();
    }

    public void ShowLoading()
    {
        if (!_isDisposed && Status != TileStatus.Playing)
        {
            Status = TileStatus.Connecting;
        }
    }

    public void Play(CameraReference camera, string cameraName, TilePlayRequest request)
    {
        if (_isDisposed)
        {
            return;
        }

        var isPlayingCamera = Equals(Camera, camera) && Status == TileStatus.Playing && _isViewReady && IsVisibleInGrid
            && _request is not null && !_isStartPending;

        if (isPlayingCamera && _request!.StreamType == request.StreamType)
        {
            // Back to the stream that is still shown (e.g. restored before the switch completed).
            if (_retiringPlayer is null)
            {
                CancelSwitch();
            }

            return;
        }

        if (isPlayingCamera && _retiringRequest?.StreamType == request.StreamType)
        {
            // The previous stream is still alive; reuse it when maximizing is reversed
            // before the surface handover has finished.
            RestoreRetiringPlayer(reportFailure: false);

            return;
        }

        if (isPlayingCamera && _zoomRenderer is null)
        {
            // Another stream of the same camera: keep showing the current picture until the new one is ready.
            BeginSwitch(request);

            return;
        }

        StopPlayer();

        if (!Equals(Camera, camera))
        {
            ResetZoom();
            _softwareFallback = false;

            _displayGeometry.Reset(request.AspectRatio);
        }

        Camera = camera;
        CameraName = cameraName;
        _request = request;
        Header = BuildHeader(cameraName);

        OnPropertyChanged(nameof(HasCamera));

        // A tile created together with a new split has no native video surface yet. Starting LibVLC
        // without it makes VLC render into its own hidden window, so the start waits for the view.
        _isStartPending = true;
        Status = TileStatus.Connecting;

        QueuePendingStart();
    }

    /// <summary>
    /// Called by the view when its native video surface is created (true) or destroyed (false).
    /// </summary>
    public void SetViewReady(bool isReady)
    {
        if (_isDisposed || _isViewReady == isReady)
        {
            return;
        }

        _isViewReady = isReady;

        if (!isReady)
        {
            StopPlayer();

            _isStartPending = _request is not null;
        }
        else
        {
            QueuePendingStart();
        }
    }

    /// <summary>
    /// Releases the stream of a hidden tile at once instead of after the grace period.
    /// </summary>
    public void ReleaseHiddenStream()
    {
        if (!IsVisibleInGrid)
        {
            OnHiddenTick(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Updates the camera name shown in the header without restarting the stream.
    /// </summary>
    public void Rename(string cameraName)
    {
        if (Camera is null)
        {
            return;
        }

        CameraName = cameraName;
        Header = BuildHeader(cameraName);
    }

    public void Close()
    {
        if (_isDisposed)
        {
            return;
        }

        PlayRequestVersion++;
        _isStartPending = false;

        _hiddenTimer.Stop();
        StopPlayer();

        Camera = null;

        ResetZoom();
        _displayGeometry.Reset();

        CameraName = null;
        _request = null;
        Header = Number.ToString();
        Status = TileStatus.Idle;
        StatusText = string.Empty;
        ErrorDetails = null;

        OnPropertyChanged(nameof(HasCamera));
    }

    public Task<bool> TakeSnapshotAsync(string filePath)
    {
        if (_isDisposed || Status != TileStatus.Playing)
        {
            return Task.FromResult(false);
        }

        var player = _player;
        var version = _streamVersion;

        return _operations.RunAsync(() =>
        {
            if (_isDisposed || version != _streamVersion)
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

            return player.TakeSnapshot(0, filePath, 0, 0);
        });
    }

    public void AcceptDrop(IReadOnlyList<CameraReference> cameras)
    {
        if (cameras.Count > 0 && CanAcceptDrop)
        {
            _host.DropCameras(this, cameras);
        }
    }

    public void Dispose()
    {
        _disposal ??= DisposeCoreAsync();
    }

    internal Rect GetPictureBounds(Size viewport)
    {
        return DisplayedZoom(_zoom).PictureBounds(viewport, DisplayAspectRatio);
    }

    internal void ZoomTo(Rect picture, Rect selection)
    {
        var displayed = DisplayedZoom(_zoom);
        var selected = displayed.Select(picture, selection);

        if (selected != displayed)
        {
            ApplyZoom(selected, updateCenter: true);
        }
    }

    internal int ReservePlayRequest()
    {
        return ++PlayRequestVersion;
    }

    internal async Task ReleaseHiddenStreamAsync()
    {
        if (IsVisibleInGrid)
        {
            return;
        }

        ReleaseHiddenStream();
        // An opening already in flight must also finish its stale-source cleanup.
        await Task.WhenAll(_openings.ToArray());
        await _operations.WhenIdle;
    }

    private static string? ReadNaturalAspectRatio(MediaPlayer player, VideoMedia? media)
    {
        if (media is not null)
        {
            foreach (var track in media.Media.Tracks)
            {
                if (track.TrackType != TrackType.Video)
                {
                    continue;
                }

                var video = track.Data.Video;
                var ratio = VideoDisplayGeometry.FromDimensions(video.Width, video.Height, video.SarNum, video.SarDen);

                if (ratio is not null)
                {
                    return ratio;
                }
            }
        }

        uint width = 0;
        uint height = 0;

        return player.Size(0, ref width, ref height) ? VideoDisplayGeometry.FromDimensions(width, height) : null;
    }

    private static PixelSize ReadPlayerSize(MediaPlayer player)
    {
        uint width = 0;
        uint height = 0;

        if (!player.Size(0, ref width, ref height) || width > int.MaxValue || height > int.MaxValue)
        {
            return default;
        }

        return new PixelSize((int)width, (int)height);
    }

    // Size of the decoded stream itself, unaffected by the fixed format of the software output.
    private static PixelSize ReadTrackSize(VideoMedia media)
    {
        foreach (var track in media.Media.Tracks)
        {
            if (track.TrackType != TrackType.Video)
            {
                continue;
            }

            var video = track.Data.Video;

            if (video.Width > 0 && video.Height > 0 && video.Width <= int.MaxValue && video.Height <= int.MaxValue)
            {
                return new PixelSize((int)video.Width, (int)video.Height);
            }
        }

        return default;
    }

    private static bool HasVideoSurface(MediaPlayer player)
    {
        return player.NsObject != IntPtr.Zero || player.Hwnd != IntPtr.Zero || player.XWindow != 0;
    }

    partial void OnIsZoomEnabledChanged(bool value)
    {
        if (!value)
        {
            ResetZoom();
        }
    }

    private VideoZoom DisplayedZoom(VideoZoom selection)
    {
        return selection.ExpandToFill(new Size(VideoWidth, VideoHeight), DisplayAspectRatio);
    }

    [RelayCommand]
    private void ZoomIn()
    {
        if (IsZoomed)
        {
            ApplyZoom(_zoom.ScaleAround(_zoomCenter, ZoomStep));
        }
    }

    [RelayCommand]
    private void ZoomOut()
    {
        if (IsZoomed)
        {
            ApplyZoom(_zoom.ScaleAround(_zoomCenter, 1 / ZoomStep));
        }
    }

    private void ApplyZoom(VideoZoom zoom, bool updateCenter = false)
    {
        if (_isDisposed || !CanZoom || _media is null || zoom == _zoom)
        {
            return;
        }

        var displayed = DisplayedZoom(zoom);

        if (displayed == VideoZoom.FullFrame)
        {
            ResetZoom();

            return;
        }

        if (IsBelowMinimumSize(zoom, displayed))
        {
            return;
        }

        if (updateCenter)
        {
            _zoomCenter = zoom.Region.Center;
        }

        _zoom = zoom;
        OnPropertyChanged(nameof(IsZoomed));

        if (_zoomRenderer is { } renderer)
        {
            IsAiLoading = IsFsrcnn;
            renderer.Update(displayed, _zoomEffect);

            return;
        }

        RestoreZoom();
    }

    // Zooming in stops before the displayed crop becomes narrower than two source pixels.
    private bool IsBelowMinimumSize(VideoZoom zoom, VideoZoom displayed)
    {
        if (!ZoomRenderer.CanRender(_videoSize))
        {
            return false;
        }

        var tooNarrow = displayed.Region.Width * _videoSize.Width < 2 && zoom.Region.Width < _zoom.Region.Width;
        var tooLow = displayed.Region.Height * _videoSize.Height < 2 && zoom.Region.Height < _zoom.Region.Height;

        return tooNarrow || tooLow;
    }

    [RelayCommand]
    private void ToggleZoomEffect(ZoomEffect mode)
    {
        if (_isDisposed || !CanZoom || !IsZoomed || _media is null || _request is null)
        {
            return;
        }

        SetZoomEffect(mode == _zoomEffect ? ZoomEffect.None : mode);

        if (_zoomRenderer is { } renderer)
        {
            renderer.Update(DisplayedZoom(_zoom), _zoomEffect);

            return;
        }

        if (_zoomEffect != ZoomEffect.None)
        {
            StartZoomRenderer();
        }
    }

    /// <summary>
    /// VLC chooses its video output when playback starts. Reopen once, then switch algorithms
    /// on the same decoded frames without another camera connection.
    /// </summary>
    private async void StartZoomRenderer()
    {
        if (_isStartingZoomRenderer)
        {
            return;
        }

        _isStartingZoomRenderer = true;

        var version = _streamVersion;
        var nativePlayer = _player;
        MediaPlayer? softwarePlayer = null;
        ZoomRenderer? renderer = null;

        try
        {
            if (!ZoomRenderer.CanRender(_videoSize))
            {
                var size = await _operations.RunAsync(() => ReadPlayerSize(nativePlayer));

                if (_zoomRenderer is null && nativePlayer == _player)
                {
                    _videoSize = size;
                }
            }

            var frameSize = _videoSize;

            if (ZoomRenderer.CanRender(frameSize))
            {
                (softwarePlayer, renderer) = await _operations.RunAsync(() =>
                {
                    var player = CreatePlayer(_libVlc);

                    return (player, new ZoomRenderer(player, frameSize, OnZoomFramePresented, OnAiFailed));
                });
            }

            if (renderer is null || softwarePlayer is null || _isDisposed || version != _streamVersion
                || nativePlayer != _player || _zoomRenderer is not null || _media is null)
            {
                AbandonZoomRenderer(softwarePlayer, renderer);

                return;
            }

            if (!IsZoomed || !CanZoom || _zoomEffect == ZoomEffect.None)
            {
                AbandonZoomRenderer(softwarePlayer, renderer);
                SetZoomEffect(ZoomEffect.None);

                return;
            }

            var trackSize = _trackSize;
            var effect = _zoomEffect;

            StopPlayer();

            _nativePlayer = _player;
            _player = softwarePlayer;
            _zoomRenderer = renderer;
            _videoSize = frameSize;
            _zoomTrackSize = trackSize;
            _resumeZoomEffect = ZoomEffect.None;

            SetZoomEffect(effect);
            renderer.Update(DisplayedZoom(_zoom), effect);
            StartPlayback();
        }
        catch (Exception exception)
        {
            AbandonZoomRenderer(softwarePlayer, renderer);
            UnhandledExceptionLogger.Log("Start zoom renderer", exception);
        }
        finally
        {
            _isStartingZoomRenderer = false;
        }
    }

    private void AbandonZoomRenderer(MediaPlayer? softwarePlayer, ZoomRenderer? renderer)
    {
        renderer?.Dispose();

        if (softwarePlayer is not null)
        {
            _ = _operations.RunAsync(softwarePlayer.Dispose);
        }

        // The stream restarted meanwhile. Apply the selected effect once it plays again.
        if (_zoomRenderer is null && _zoomEffect != ZoomEffect.None && IsZoomed)
        {
            _resumeZoomEffect = _zoomEffect;
            SetZoomEffect(ZoomEffect.None);
        }
    }

    private void ResumeZoomEffect()
    {
        if (_resumeZoomEffect == ZoomEffect.None || _zoomRenderer is not null || _isStartingZoomRenderer
            || Status != TileStatus.Playing || !IsZoomed || !CanZoom)
        {
            return;
        }

        var effect = _resumeZoomEffect;

        _resumeZoomEffect = ZoomEffect.None;
        SetZoomEffect(effect);
        StartZoomRenderer();
    }

    // The software output has a fixed frame size. Rebuild it when the stream's resolution changes.
    private void RestartZoomEffect()
    {
        StopPlayer();

        _isStartPending = true;
        Status = TileStatus.Connecting;

        QueuePendingStart();
    }

    private void OnZoomFramePresented(WriteableBitmap frame, bool preview)
    {
        IsAiLoading = preview;
        ZoomFrame = frame;

        OnPropertyChanged(nameof(ZoomFrame));
    }

    private void OnAiFailed()
    {
        SetZoomEffect(ZoomEffect.None);

        IsAiUnavailable = true;

        _zoomRenderer?.Update(DisplayedZoom(_zoom), _zoomEffect);
    }

    private void SetZoomEffect(ZoomEffect mode)
    {
        _zoomEffect = mode;
        IsAiLoading = IsFsrcnn;
        IsAiUnavailable = false;

        OnPropertyChanged(nameof(IsLaplacian));
        OnPropertyChanged(nameof(IsUnsharpMask));
        OnPropertyChanged(nameof(IsThreshold));
        OnPropertyChanged(nameof(IsFsrcnn));
    }

    [RelayCommand]
    private void ResetZoom()
    {
        _resumeZoomEffect = ZoomEffect.None;

        if (_isDisposed || !IsZoomed)
        {
            return;
        }

        _zoom = VideoZoom.FullFrame;
        OnPropertyChanged(nameof(IsZoomed));

        if (_zoomRenderer is null)
        {
            SetZoomEffect(ZoomEffect.None);
            SetCrop(_player, string.Empty);

            return;
        }

        StopPlayer();

        _resumeZoomEffect = ZoomEffect.None;
        _isStartPending = true;
        Status = TileStatus.Connecting;

        QueuePendingStart();
    }

    private void RestoreZoom()
    {
        if (_zoomRenderer is { } renderer)
        {
            renderer.Update(DisplayedZoom(_zoom), _zoomEffect);

            return;
        }

        if (!IsZoomed)
        {
            return;
        }

        if (!ZoomRenderer.CanRender(_videoSize))
        {
            RefreshVideoSize();

            return;
        }

        var geometry = DisplayedZoom(_zoom).CropGeometry((uint)_videoSize.Width, (uint)_videoSize.Height);

        SetCrop(_player, geometry);
    }

    /// <summary>Reads the picture size off the UI thread and applies the zoom once it is known.</summary>
    private async void RefreshVideoSize()
    {
        if (_isReadingVideoSize)
        {
            return;
        }

        _isReadingVideoSize = true;

        var player = _player;
        var version = _streamVersion;

        try
        {
            var size = await _operations.RunAsync(() => ReadPlayerSize(player));

            if (_isDisposed || version != _streamVersion || player != _player || _zoomRenderer is not null
                || !ZoomRenderer.CanRender(size))
            {
                return;
            }

            _videoSize = size;

            RestoreZoom();
        }
        catch (Exception exception)
        {
            UnhandledExceptionLogger.Log("Read video size", exception);
        }
        finally
        {
            _isReadingVideoSize = false;
        }
    }

    /// <summary>Stores a size sampled on the VLC queue for the current player.</summary>
    private void UpdateVideoSize(PixelSize playerSize, PixelSize trackSize)
    {
        if (_zoomRenderer is null)
        {
            if (ZoomRenderer.CanRender(playerSize))
            {
                _videoSize = playerSize;
            }

            if (trackSize != default)
            {
                _trackSize = trackSize;
            }

            ResumeZoomEffect();

            return;
        }

        if (trackSize == default)
        {
            return;
        }

        if (_zoomTrackSize == default)
        {
            _zoomTrackSize = trackSize;
        }
        else if (trackSize != _zoomTrackSize)
        {
            RestartZoomEffect();
        }
    }

    private void SetAspectRatio(MediaPlayer player, string? ratio)
    {
        if (_displayStates.GetOrCreateValue(player).ChangeAspectRatio(ratio))
        {
            _ = _operations.RunAsync(() => player.AspectRatio = ratio);
        }
    }

    private void SetCrop(MediaPlayer player, string geometry)
    {
        if (_displayStates.GetOrCreateValue(player).ChangeCropGeometry(geometry))
        {
            _ = _operations.RunAsync(() => player.CropGeometry = geometry);
        }
    }

    // Called before queuing the start, which resets both values on the VLC queue in the same order.
    private void MarkDisplayReset(MediaPlayer player, string? ratio)
    {
        var state = _displayStates.GetOrCreateValue(player);

        state.ChangeAspectRatio(ratio);
        state.ChangeCropGeometry(string.Empty);
    }

    // A skipped start leaves the player's values unknown, so the next change is always applied.
    private void ForgetDisplayState(MediaPlayer player)
    {
        _displayStates.Remove(player);
    }

    private void QueuePendingStart()
    {
        // A split/maximize changes the native surface size. Start after its layout has completed.
        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed || !_isViewReady || !IsVisibleInGrid || !_isStartPending || _request is null)
            {
                return;
            }

            _isStartPending = false;

            StartPlayback();
        }, DispatcherPriority.Background);
    }

    partial void OnIsVisibleInGridChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPrimaryViewVisible));
        OnPropertyChanged(nameof(IsSecondaryViewVisible));

        if (_isDisposed)
        {
            return;
        }

        // A hidden tile keeps playing for a grace period, so restoring the split is instant
        // and maximizing does not wait for every other player to stop.
        if (value)
        {
            _hiddenTimer.Stop();

            _lastFrameAt = Stopwatch.GetTimestamp();

            QueuePendingStart();
        }
        else if (_request is not null)
        {
            _hiddenTimer.Stop();

            if (HiddenStreamTimeout <= TimeSpan.Zero)
            {
                OnHiddenTick(this, EventArgs.Empty);

                return;
            }

            _hiddenTimer.Interval = HiddenStreamTimeout;

            _hiddenTimer.Start();
        }
    }

    private void OnHiddenTick(object? sender, EventArgs e)
    {
        _hiddenTimer.Stop();

        if (_isDisposed || IsVisibleInGrid || _request is null || _isStartPending)
        {
            return;
        }

        // Release the connection and decoder of a stream nobody sees; showing the tile reopens it.
        StopPlayer();

        _isStartPending = true;
        Status = TileStatus.Connecting;
        StatusText = string.Empty;
        ErrorDetails = null;
    }

    private async Task DisposeCoreAsync()
    {
        PlayRequestVersion++;
        _isDisposed = true;

        _reconnectTimer.Tick -= OnReconnectTick;
        _progressTimer.Tick -= OnProgressTick;
        _switchTimer.Tick -= OnSwitchTick;

        _hiddenTimer.Stop();

        _hiddenTimer.Tick -= OnHiddenTick;
        Localizer.Instance.LanguageChanged -= OnLanguageChanged;

        StopPlayer();
        // Finish native stops while the surfaces still exist, then detach on the UI thread.
        await Task.WhenAll(_openings);
        await _operations.WhenIdle;

        PrimaryPlayer = null;
        SecondaryPlayer = null;

        OnPropertyChanged(nameof(PrimaryPlayer));
        OnPropertyChanged(nameof(SecondaryPlayer));
        await _operations.RunAsync(() =>
        {
            _primaryPlayer.Dispose();
            _secondaryPlayer.Dispose();
        });
    }

    private void TrackOpening(Task task)
    {
        _openings.RemoveAll(opening => opening.IsCompleted);
        _openings.Add(task);
    }

    private void StopMedia(MediaPlayer player, VideoMedia? media)
    {
        _ = _operations.RunAsync(() => VideoMedia.Stop(player, media));
    }

    private void SetMute(MediaPlayer player, bool muted)
    {
        _ = _operations.RunAsync(() => player.Mute = muted);
    }

    [RelayCommand]
    private void Select()
    {
        _host.SelectTile(this);
    }

    [RelayCommand]
    private void ToggleMaximize()
    {
        _host.ToggleMaximize(this);
    }

    partial void OnIsAudioEnabledChanged(bool value)
    {
        if (!_isDisposed)
        {
            SetMute(_player, !value);
        }

        // Audio is left out of the media unless enabled, so the stream is reopened with or without it.
        if (_isDisposed || _request is null || _isStartPending)
        {
            return;
        }

        StopPlayer();

        _isStartPending = true;
        Status = TileStatus.Connecting;

        QueuePendingStart();
    }

    private void StartPlayback()
    {
        TrackOpening(StartPlaybackAsync());
    }

    private async Task StartPlaybackAsync()
    {
        if (_request is null || _isDisposed || !_isViewReady)
        {
            return;
        }

        if (!IsVisibleInGrid)
        {
            _isStartPending = true;

            return;
        }

        _reconnectTimer.Stop();

        var request = _request;
        var player = _player;
        var version = ++_streamVersion;
        var withAudio = IsAudioEnabled;
        var hardware = _zoomRenderer is null && VideoPlayerFactory.UseHardwareDecoding && !_softwareFallback;
        Status = TileStatus.Connecting;
        StatusText = string.Empty;
        ErrorDetails = null;

        _displayGeometry.Learn(request.AspectRatio);

        var ratio = DisplayAspectRatio;

        try
        {
            var media = await _operations.RunAsync(() => VideoMedia.Create(_libVlc, request.Source,
                request.Username, request.Password, request.NetworkCachingMs, withAudio, request.MaxFrameRate));

            if (_isDisposed || version != _streamVersion)
            {
                await _operations.RunAsync(media.Dispose);

                return;
            }

            _media = media;
            _isAspectRatioReported = false;
            _lastDisplayedFrames = 0;
            _lastFrameAt = Stopwatch.GetTimestamp();

            MarkDisplayReset(player, ratio);

            var started = await _operations.RunAsync(() =>
            {
                if (_isDisposed || version != _streamVersion)
                {
                    return false;
                }

                player.EnableHardwareDecoding = hardware;
                player.CropGeometry = string.Empty;
                player.AspectRatio = ratio;
                player.Mute = !withAudio;

                return player.Play(media.Media);
            });

            if (_isDisposed || version != _streamVersion)
            {
                ForgetDisplayState(player);

                return;
            }

            if (!started)
            {
                HandleFailure(Localizer.Text("Tile_CannotPlay"));

                return;
            }

            _progressTimer.Start();
            QueuePlayerEvent(player, VLCState.Playing);
        }
        catch (Exception exception)
        {
            if (!_isDisposed && version == _streamVersion)
            {
                HandleFailure(exception.Message, exception);
            }
        }
    }

    private void StopPlayer()
    {
        _streamVersion++;

        CancelSwitch();
        _reconnectTimer.Stop();
        _progressTimer.Stop();

        var media = _media;
        _media = null;

        StopMedia(_player, media);

        _videoSize = default;
        _trackSize = default;

        if (_nativePlayer is not { } native)
        {
            return;
        }

        var softwarePlayer = _player;

        _player = native;
        _nativePlayer = null;
        ZoomFrame = null;
        OnPropertyChanged(nameof(ZoomFrame));

        _zoomRenderer?.Dispose();
        _zoomRenderer = null;
        _zoomTrackSize = default;

        // A restart with the same camera and zoom (reconnect, stream change, new resolution) applies the effect again.
        _resumeZoomEffect = _zoomEffect;
        SetZoomEffect(ZoomEffect.None);

        _ = _operations.RunAsync(softwarePlayer.Dispose);
    }

    private void HandleFailure(string message, Exception? exception = null)
    {
        if (_request is null || _isDisposed)
        {
            return;
        }

        Status = TileStatus.Error;

        _progressTimer.Stop();
        DeviceOperationErrors.Report($"Video playback: {Header}", exception ?? new DeviceCommunicationException(message));

        StatusText = Localizer.Format("Tile_Reconnecting", ReconnectDelay.TotalSeconds.ToString("0"));
        ErrorDetails = message;

        _reconnectTimer.Start();
    }

    private MediaPlayer CreatePlayer(LibVLC libVlc)
    {
        var player = VideoPlayerFactory.Create(libVlc);

        // LibVLCSharp does not pass the player as the event sender, so each player gets its own handlers.
        player.Playing += (_, _) => QueuePlayerEvent(player, VLCState.Playing);
        player.EncounteredError += (_, _) => QueuePlayerEvent(player, VLCState.Error);
        player.EndReached += (_, _) => QueuePlayerEvent(player, VLCState.Ended);

        return player;
    }

    /// <summary>
    /// Opens the stream on the hidden player while the shown one keeps playing; the views swap once the
    /// new stream displays its first picture (see <see cref="OnSwitchTick"/>).
    /// </summary>
    private void BeginSwitch(TilePlayRequest request)
    {
        if (_switchRequest?.StreamType == request.StreamType)
        {
            return;
        }

        TrackOpening(BeginSwitchAsync(request));
    }

    private async Task BeginSwitchAsync(TilePlayRequest request)
    {
        PreserveDisplayGeometry();
        CancelSwitch();

        var version = _switchVersion;
        var player = InactivePlayer;

        _switchRequest = request;
        var hardware = VideoPlayerFactory.UseHardwareDecoding && !_softwareFallback;
        var withAudio = IsAudioEnabled;

        _displayGeometry.Learn(request.AspectRatio);

        var ratio = DisplayAspectRatio;

        try
        {
            var hasSurface = await _operations.RunAsync(() => HasVideoSurface(player));

            if (_isDisposed || version != _switchVersion)
            {
                return;
            }

            if (!hasSurface)
            {
                CancelSwitch();
                ReportSwitchFailure(Localizer.Text("Tile_SwitchFailed"));

                return;
            }

            var media = await _operations.RunAsync(() => VideoMedia.Create(_libVlc, request.Source,
                request.Username, request.Password, request.NetworkCachingMs, withAudio, request.MaxFrameRate));

            if (_isDisposed || version != _switchVersion)
            {
                await _operations.RunAsync(media.Dispose);

                return;
            }

            _switchMedia = media;

            MarkDisplayReset(player, ratio);

            var started = await _operations.RunAsync(() =>
            {
                if (_isDisposed || version != _switchVersion)
                {
                    return false;
                }

                player.EnableHardwareDecoding = hardware;
                player.CropGeometry = string.Empty;
                player.Mute = !withAudio;
                player.AspectRatio = ratio;

                return player.Play(media.Media);
            });

            if (_isDisposed || version != _switchVersion)
            {
                ForgetDisplayState(player);

                return;
            }

            if (!started)
            {
                CancelSwitch();
                ReportSwitchFailure(Localizer.Text("Tile_SwitchFailed"));

                return;
            }

            _switchStartedAt = Stopwatch.GetTimestamp();

            _switchTimer.Start();
        }
        catch (Exception exception)
        {
            if (_isDisposed || version != _switchVersion)
            {
                return;
            }

            CancelSwitch();
            ReportSwitchFailure(exception.Message, exception);
        }
    }

    /// <summary>
    /// Tells the host the proportions of a playing main stream, once its picture size is known.
    /// </summary>
    private void ReportAspectRatio(string? aspectRatio)
    {
        if (_media is null || _isAspectRatioReported || Camera is null || _request?.StreamType != StreamType.Main)
        {
            return;
        }

        if (aspectRatio is null)
        {
            return;
        }

        _isAspectRatioReported = true;

        _host.ReportMainAspectRatio(Camera, aspectRatio);
    }

    private void PreserveDisplayGeometry(string? naturalRatio = null)
    {
        if (_media is null)
        {
            return;
        }

        _displayGeometry.Learn(naturalRatio);

        if (DisplayAspectRatio is not null)
        {
            ApplyDisplayAspectRatio();
        }
        else
        {
            RestoreZoom();
        }
    }

    private async void OnSwitchTick(object? sender, EventArgs e)
    {
        // The timer can fire again while VLC is busy. Keep at most one sample in flight.
        if (_checkingSwitch || _isDisposed)
        {
            return;
        }

        _checkingSwitch = true;

        var version = _switchVersion;

        try
        {
            if (_retiringPlayer is not null && _media is { } current)
            {
                if (Stopwatch.GetElapsedTime(_handoverStartedAt) < SurfaceHandoverDelay)
                {
                    return;
                }

                var displayed = await _operations.RunAsync(() => current.Media.Statistics.DisplayedPictures);

                if (_isDisposed || version != _switchVersion || current != _media)
                {
                    return;
                }

                if (displayed > _handoverDisplayedFrames)
                {
                    ReleaseRetiringPlayer();
                    _switchTimer.Stop();
                }
                else if (Stopwatch.GetElapsedTime(_handoverStartedAt) >= SurfaceHandoverTimeout)
                {
                    RestoreRetiringPlayer();
                }

                return;
            }

            if (_switchMedia is not { } media || _switchRequest is null)
            {
                _switchTimer.Stop();

                return;
            }

            var player = InactivePlayer;
            var sample = await _operations.RunAsync(() =>
            {
                var state = player.State;
                var frames = media.Media.Statistics.DisplayedPictures;
                var ratio = state == VLCState.Playing && frames > 0 ? ReadNaturalAspectRatio(player, media) : null;
                var size = ratio is null ? default : ReadPlayerSize(player);
                var track = ratio is null ? default : ReadTrackSize(media);

                return (state, frames, ratio, size, track);
            });

            if (_isDisposed || version != _switchVersion || media != _switchMedia)
            {
                return;
            }

            if (sample.state is VLCState.Error or VLCState.Ended || Stopwatch.GetElapsedTime(_switchStartedAt) > SwitchTimeout)
            {
                var message = media.ErrorMessage ?? Localizer.Text("Tile_SwitchFailed");

                CancelSwitch();
                ReportSwitchFailure(message);
            }
            else if (sample.ratio is not null)
            {
                CompleteSwitch(sample.frames, sample.ratio, sample.size, sample.track);
            }
        }
        catch (Exception exception)
        {
            if (!_isDisposed && version == _switchVersion)
            {
                CancelSwitch();
                ReportSwitchFailure(exception.Message, exception);
            }
        }
        finally
        {
            _checkingSwitch = false;
        }
    }

    private void ReportSwitchFailure(string message, Exception? exception = null)
    {
        ErrorDetails = message;

        DeviceOperationErrors.Report($"Switch video stream: {Header}", exception ?? new DeviceCommunicationException(message));
    }

    private void CompleteSwitch(int frames, string naturalRatio, PixelSize playerSize, PixelSize trackSize)
    {
        var oldPlayer = _player;
        var oldMedia = _media;
        var oldRequest = _request;

        _player = InactivePlayer;
        _media = _switchMedia;
        _request = _switchRequest;
        _switchMedia = null;
        _switchRequest = null;
        _retiringPlayer = oldPlayer;
        _retiringMedia = oldMedia;
        _retiringRequest = oldRequest;
        _handoverStartedAt = Stopwatch.GetTimestamp();
        _handoverDisplayedFrames = frames;
        _videoSize = default;
        _trackSize = default;

        UpdateVideoSize(playerSize, trackSize);
        SetMute(_player, !IsAudioEnabled);
        PreserveDisplayGeometry(naturalRatio);

        _isAspectRatioReported = false;
        _lastDisplayedFrames = 0;
        _lastFrameAt = Stopwatch.GetTimestamp();

        ReportAspectRatio(naturalRatio);
        OnPropertyChanged(nameof(IsPrimaryPlayerActive));
        // Always map the incoming surface first. Hiding the outgoing surface is a
        // separate timer step, after layout and native painting have had time to run.
        OnPropertyChanged(ReferenceEquals(_player, _primaryPlayer)
            ? nameof(IsPrimaryViewVisible) : nameof(IsSecondaryViewVisible));

        if (CameraName is not null)
        {
            Header = BuildHeader(CameraName);
        }
    }

    private void ReleaseRetiringPlayer()
    {
        var player = _retiringPlayer;
        var media = _retiringMedia;
        _retiringPlayer = null;
        _retiringMedia = null;
        _retiringRequest = null;

        if (player is null)
        {
            return;
        }

        OnPropertyChanged(ReferenceEquals(player, _primaryPlayer)
            ? nameof(IsPrimaryViewVisible) : nameof(IsSecondaryViewVisible));
        StopMedia(player, media);
    }

    private void RestoreRetiringPlayer(bool reportFailure = true)
    {
        var failedPlayer = _player;
        var failedMedia = _media;
        _player = _retiringPlayer!;
        _media = _retiringMedia;
        _request = _retiringRequest;
        _retiringPlayer = null;
        _retiringMedia = null;
        _retiringRequest = null;

        _switchTimer.Stop();

        _lastDisplayedFrames = 0;
        _lastFrameAt = Stopwatch.GetTimestamp();
        _isAspectRatioReported = false;

        _videoSize = default;
        _trackSize = default;

        SetMute(_player, !IsAudioEnabled);
        PreserveDisplayGeometry();

        if (!IsZoomed)
        {
            SetCrop(_player, string.Empty);
        }

        OnPropertyChanged(nameof(IsPrimaryPlayerActive));
        OnPropertyChanged(nameof(IsPrimaryViewVisible));
        OnPropertyChanged(nameof(IsSecondaryViewVisible));
        StopMedia(failedPlayer, failedMedia);

        if (CameraName is not null)
        {
            Header = BuildHeader(CameraName);
        }

        if (reportFailure)
        {
            ReportSwitchFailure(Localizer.Text("Tile_SwitchFailed"));
        }
    }

    private void CancelSwitch()
    {
        _switchVersion++;

        _switchTimer.Stop();
        ReleaseRetiringPlayer();

        if (_switchMedia is null)
        {
            _switchRequest = null;

            return;
        }

        StopMedia(InactivePlayer, _switchMedia);

        _switchMedia = null;
        _switchRequest = null;
    }

    private string BuildHeader(string cameraName)
    {
        var stream = _request?.StreamType == StreamType.Sub ? "SUB" : "MAIN";

        return $"{Number} · {cameraName} · {stream}";
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(OverlayText));
        OnPropertyChanged(nameof(HeaderTip));
    }

    private void OnReconnectTick(object? sender, EventArgs e)
    {
        _reconnectTimer.Stop();

        if (_request is null || _isDisposed)
        {
            return;
        }

        StopPlayer();
        StartPlayback();
    }

    private async void OnProgressTick(object? sender, EventArgs e)
    {
        if (_checkingProgress || _media is not { } media || _request is null || _isDisposed || !IsVisibleInGrid || !_isViewReady)
        {
            return;
        }

        _checkingProgress = true;

        var player = _player;
        var readRatio = _displayGeometry.AspectRatio is null || (!_isAspectRatioReported && _request.StreamType == StreamType.Main);

        try
        {
            var sample = await _operations.RunAsync(() =>
                (media.Media.Statistics, Ratio: readRatio ? ReadNaturalAspectRatio(player, media) : null,
                    Size: ReadPlayerSize(player), Track: ReadTrackSize(media)));

            if (_isDisposed || media != _media || _request is null || !IsVisibleInGrid || !_isViewReady || !_progressTimer.IsEnabled)
            {
                return;
            }

            UpdateVideoSize(sample.Size, sample.Track);

            if (_isDisposed || media != _media)
            {
                return;
            }

            PreserveDisplayGeometry(sample.Ratio);
            ReportAspectRatio(sample.Ratio);

            var stats = sample.Statistics;

            if (stats.DisplayedPictures != _lastDisplayedFrames)
            {
                _lastDisplayedFrames = stats.DisplayedPictures;
                _lastFrameAt = Stopwatch.GetTimestamp();

                return;
            }

            if (Stopwatch.GetElapsedTime(_lastFrameAt) < TimeSpan.FromSeconds(15))
            {
                return;
            }

            // VLC can remain in Playing with a stalled hardware decoder and never raise an error.
            UnhandledExceptionLogger.Log(
                $"Video stalled: {Header}; stream={_request.StreamType}; decoded={stats.DecodedVideo}; displayed={stats.DisplayedPictures}; lost={stats.LostPictures}; software={_softwareFallback}", null);
            StopPlayer();

            if (!_softwareFallback && stats.DecodedVideo > 0)
            {
                _softwareFallback = true;
                _isStartPending = true;

                QueuePendingStart();
            }
            else
            {
                HandleFailure(Localizer.Text("Tile_Stalled"));
            }
        }
        catch (Exception exception)
        {
            if (!_isDisposed && media == _media)
            {
                HandleFailure(exception.Message, exception);
            }
        }
        finally
        {
            _checkingProgress = false;
        }
    }

    // Native callbacks may arrive during Stop or after the player has been reused.
    private void QueuePlayerEvent(MediaPlayer player, VLCState expected)
    {
        Dispatcher.UIThread.Post(() => _ = HandlePlayerEventAsync(player, expected), DispatcherPriority.Background);
    }

    private async Task HandlePlayerEventAsync(MediaPlayer player, VLCState expected)
    {
        if (_isDisposed || player != _player || _media is not { } media || _isStartPending || !_isViewReady)
        {
            return;
        }

        try
        {
            var sample = await _operations.RunAsync(() =>
            {
                var state = player.State;
                var isPlaying = state == VLCState.Playing;
                var ratio = isPlaying ? ReadNaturalAspectRatio(player, media) : null;
                var size = isPlaying ? ReadPlayerSize(player) : default;
                var track = isPlaying ? ReadTrackSize(media) : default;

                return (state, ratio, size, track);
            });

            if (_isDisposed || media != _media || player != _player || sample.state != expected || !_isViewReady)
            {
                return;
            }

            if (expected != VLCState.Playing)
            {
                var fallback = Localizer.Text(expected == VLCState.Error ? "Tile_CannotPlay" : "Tile_Interrupted");

                HandleFailure(media.ErrorMessage ?? fallback);

                return;
            }

            SetMute(player, !IsAudioEnabled);
            PreserveDisplayGeometry(sample.ratio);

            Status = TileStatus.Playing;

            ReportAspectRatio(sample.ratio);

            StatusText = string.Empty;
            ErrorDetails = null;

            UpdateVideoSize(sample.size, sample.track);
        }
        catch (Exception exception)
        {
            if (!_isDisposed && media == _media)
            {
                HandleFailure(exception.Message, exception);
            }
        }
    }
}
