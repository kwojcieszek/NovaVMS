using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using NovaVMS.App.Models;
using NovaVMS.App.Services;
using NovaVMS.Core.Abstractions;
using NovaVMS.Core.Exceptions;
using NovaVMS.Core.Models;
using NovaVMS.Presentation.Localization;
using NovaVMS.Presentation.ViewModels;

namespace NovaVMS.App.ViewModels;

/// <summary>
/// Live view grid with selectable split, single-tile maximize and drag-and-drop of cameras.
/// </summary>
public sealed partial class LiveViewViewModel : ViewModelBase, ITileHost, IDisposable
{
    private readonly LibVLC _libVlc;
    private readonly ConfigurationService _configuration;
    private readonly IDeviceClientFactory _clientFactory;
    private readonly StatusBarService _statusBar;
    private readonly IDialogService _dialogs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveSavedViewName))]
    private Guid? _activeSavedViewId;

    private bool _isShutDown;
    private bool _isPageActive = true;
    private bool _autoPaused;
    private bool _isPaused;
    private readonly Dictionary<VideoTileViewModel, int> _pendingPlayRequests = new();
    private Task _layoutChange = Task.CompletedTask;
    private int _layoutVersion;

    [ObservableProperty]
    private string? _activeGroup;

    private bool _checkingGroupLayout;
    private IReadOnlyList<CameraReference> _groupCameras = Array.Empty<CameraReference>();
    private HashSet<int> _emptySlots = new();
    private bool _restoringGroup;
    private bool _assigningTiles;
    private int _groupVersion;
    private readonly Dictionary<VideoTileViewModel, CameraReference> _assignments = new();
    private Task? _disposal;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<Task> _clientOpenings = new();
    private readonly DispatcherTimer _resizeStreamTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    [ObservableProperty]
    private GridLayoutOption _selectedLayout = GridLayoutOption.Find(4);

    [ObservableProperty]
    private int _rows = 1;

    [ObservableProperty]
    private int _columns = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCamera))]
    [NotifyCanExecuteChangedFor(nameof(CloseSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleAudioCommand))]
    [NotifyCanExecuteChangedFor(nameof(TakeSnapshotCommand))]
    private VideoTileViewModel? _selectedTile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMaximized))]
    private VideoTileViewModel? _maximizedTile;

    [ObservableProperty]
    private bool _showTileTitles = true;

    /// <summary>
    /// Only the camera grid fills the window; the header, tree and toolbars are hidden until Esc.
    /// </summary>
    [ObservableProperty]
    private bool _isVideoOnly;

    private TimeSpan HiddenStreamTimeout => TimeSpan.FromSeconds(Math.Max(0, _configuration.Current.Settings.HiddenTileReleaseSeconds));

    public Task Disposal => _disposal ?? Task.CompletedTask;

    public IReadOnlyList<GridLayoutOption> Layouts => GridLayoutOption.All;

    public ObservableCollection<VideoTileViewModel> Tiles { get; } = new();

    public CameraReference? SelectedCamera => SelectedTile?.Camera;

    public bool IsMaximized => MaximizedTile is not null;

    public bool IsPaused => _isPaused;

    public UserSessionService Session { get; }

    public string ActiveSavedViewName => _configuration.Current.Views.FirstOrDefault(view => view.Id == ActiveSavedViewId)?.Name ?? string.Empty;

    public bool StretchVideo => _configuration.Current.Settings.VideoAspectMode == VideoAspectMode.Fit;

    /// <summary>
    /// A group's tiles follow its configured cameras (edited in the settings); only views and
    /// free layouts accept cameras dragged from the tree. A saved view also needs the permission to change views.
    /// </summary>
    public bool CanDropCameras => ActiveGroup is null && (ActiveSavedViewId is null || Session.CanEditViews);

    public LiveViewViewModel(
        LibVLC libVlc,
        ConfigurationService configuration,
        IDeviceClientFactory clientFactory,
        StatusBarService statusBar,
        IDialogService dialogs,
        UserSessionService session)
    {
        _libVlc = libVlc;
        _configuration = configuration;
        _clientFactory = clientFactory;
        _statusBar = statusBar;
        _dialogs = dialogs;
        Session = session;

        _resizeStreamTimer.Tick += OnResizeStreamTick;

        _configuration.Changed += OnConfigurationChanged;
        Localizer.Instance.LanguageChanged += OnLanguageChanged;

        ApplyLayout(SelectedLayout);
    }

    public void ReportVideoHeight(VideoTileViewModel tile)
    {
        if (_isShutDown || !Tiles.Contains(tile))
        {
            return;
        }

        _resizeStreamTimer.Stop();
        _resizeStreamTimer.Start();
    }

    public void ApplyDefaultLayout()
    {
        SelectedLayout = GridLayoutOption.Find(_configuration.Current.Settings.DefaultLayoutId, _configuration.Current.Settings.DefaultLayoutCount);
    }

    public async void ShowGroup(string key, IReadOnlyList<CameraReference> cameras)
    {
        try
        {
            await ShowGroupAsync(key, cameras);
        }
        catch (Exception exception)
        {
            DeviceOperationErrors.Report("Opening camera group", exception);
        }
    }

    /// <summary>
    /// Forgets the remembered split and camera placement of a group. A group shown at the moment
    /// is rearranged at once: its cameras fill the current split in the group's order.
    /// </summary>
    public void ResetGroupView(string key, IReadOnlyList<CameraReference> cameras)
    {
        if (_isShutDown)
        {
            return;
        }

        var removed = _configuration.Current.GroupLiveViews.Remove(key);

        if (ActiveGroup == key && !_restoringGroup)
        {
            _groupCameras = cameras.ToArray();
            _emptySlots = new();
            MaximizedTile = null;
            var available = _groupCameras.Where(camera => _configuration.FindCamera(camera) is not null).ToArray();

            AssignTiles(Tiles.Select((_, index) => index < available.Length ? available[index] : null).ToList());

            SelectedTile = Tiles.FirstOrDefault();

            OnPropertyChanged(nameof(SelectedCamera));
            CheckCurrentGroupLayout();
        }

        if (removed)
        {
            _ = SaveGroupViewsAsync();
        }
    }

    public async Task ShowSavedViewAsync(Guid id)
    {
        RememberSavedView();

        var view = _configuration.Current.Views.FirstOrDefault(candidate => candidate.Id == id)?.Copy();

        if (view is null || _isShutDown)
        {
            return;
        }

        RememberGroup();

        var version = ++_groupVersion;
        ActiveGroup = null;
        _groupCameras = Array.Empty<CameraReference>();
        ActiveSavedViewId = null;
        _restoringGroup = true;

        try
        {
            ClearTiles();

            MaximizedTile = null;
            _emptySlots = view.Layout.EmptySlots.ToHashSet();
            SelectedLayout = GridLayoutOption.Find(view.Layout.LayoutId, view.Layout.LayoutCount);

            await _layoutChange;

            if (_isShutDown || version != _groupVersion)
            {
                return;
            }

            AssignTiles(Tiles.Select((_, index) => index < view.Layout.Cameras.Count
                && view.Layout.Cameras[index] is { } camera && _configuration.FindCamera(camera) is not null ? camera : null).ToList());

            SelectedTile = Tiles.FirstOrDefault();

            if (view.MaximizedTileIndex is { } maximized && maximized >= 0 && maximized < Tiles.Count)
            {
                MaximizedTile = Tiles[maximized];
            }

            ActiveSavedViewId = id;
            _statusBar.Message = Localizer.Format("Views_Opened", view.Name);
        }
        finally
        {
            if (version == _groupVersion)
            {
                _restoringGroup = false;
            }
        }
    }

    /// <summary>
    /// Restores the grid split when a single tile is maximized.
    /// </summary>
    [RelayCommand]
    public void RestoreLayout()
    {
        if (!_isShutDown)
        {
            MaximizedTile = null;
        }
    }

    /// <summary>
    /// Opens a camera in the selected tile, or in the first free tile when the selected one is busy.
    /// </summary>
    public void OpenCamera(CameraReference camera)
    {
        var target = SelectedTile;

        if (target is null || target.HasCamera || HasPendingPlay(target))
        {
            target = Tiles.FirstOrDefault(tile => !tile.HasCamera && !HasPendingPlay(tile)) ?? target ?? Tiles.FirstOrDefault();
        }

        if (target is null)
        {
            return;
        }

        PlayOnTile(target, camera);

        SelectedTile = target;
    }

    /// <summary>
    /// Shows given cameras (e.g. a whole group) in the currently selected split.
    /// Cameras beyond the grid capacity are reported without changing the user's layout.
    /// Nothing is reopened when exactly these cameras are already shown.
    /// </summary>
    public void ShowCameras(IReadOnlyList<CameraReference> cameras)
    {
        if (cameras.Count == 0 || IsShowing(cameras))
        {
            return;
        }

        MaximizedTile = null;

        foreach (var tile in Tiles)
        {
            _emptySlots.Add(tile.Index);
        }

        AssignTiles(Tiles.Select((_, index) => index < cameras.Count ? cameras[index] : null).ToList());

        SelectedTile = Tiles.FirstOrDefault();

        OnPropertyChanged(nameof(SelectedCamera));

        if (cameras.Count > Tiles.Count)
        {
            _statusBar.Message = Localizer.Format("Live_OpenedPartially", Tiles.Count, cameras.Count);
        }
    }

    /// <summary>
    /// Stops every stream before the window and its native video surfaces are destroyed.
    /// </summary>
    public void Shutdown()
    {
        if (_isShutDown)
        {
            return;
        }

        RememberSavedView();

        _isShutDown = true;

        _resizeStreamTimer.Stop();

        _resizeStreamTimer.Tick -= OnResizeStreamTick;

        RememberGroup();
        _lifetime.Cancel();

        _configuration.Changed -= OnConfigurationChanged;
        Localizer.Instance.LanguageChanged -= OnLanguageChanged;

        foreach (var tile in Tiles)
        {
            tile.Close();
        }
    }

    public void Dispose()
    {
        _disposal ??= DisposeCoreAsync();
    }

    public void SelectTile(VideoTileViewModel tile)
    {
        SelectedTile = tile;
    }

    public void ToggleMaximize(VideoTileViewModel tile)
    {
        if (_isShutDown || !Tiles.Contains(tile))
        {
            return;
        }

        SelectedTile = tile;
        // Resize the live surface immediately. The tile keeps the outgoing stream playing
        // while the replacement stream connects and renders its first pictures.
        MaximizedTile = ReferenceEquals(MaximizedTile, tile) ? null : tile;
    }

    public async void ReportMainAspectRatio(CameraReference camera, string aspectRatio)
    {
        var channel = _configuration.FindCamera(camera)?.Channel;

        if (channel is null || channel.MainAspectRatio == aspectRatio)
        {
            return;
        }

        channel.MainAspectRatio = aspectRatio;

        try
        {
            await _configuration.SaveAsync();
        }
        catch (Exception exception) when (DeviceFailure.IsExpected(exception))
        {
            _statusBar.Message = DeviceOperationErrors.Report("Saving camera proportions", exception);
        }
    }

    public void DropCameras(VideoTileViewModel tile, IReadOnlyList<CameraReference> cameras)
    {
        if (!CanDropCameras)
        {
            return;
        }

        if (cameras.Count == 1)
        {
            PlayOnTile(tile, cameras[0]);

            SelectedTile = tile;

            return;
        }

        ShowCameras(cameras);
    }

    /// <summary>
    /// Called when the live view page is shown or hidden. Streams of a hidden page are released
    /// after the tiles' grace period and reopened when the page is shown again.
    /// </summary>
    public void SetPageActive(bool active)
    {
        if (_isShutDown || _isPageActive == active)
        {
            return;
        }

        _isPageActive = active;

        UpdateTileVisibility();
    }

    /// <summary>
    /// Releases the streams of the hidden page at once, e.g. when a recording needs the recorder's bandwidth.
    /// </summary>
    public void ReleaseHiddenStreams()
    {
        if (_isShutDown || _isPageActive)
        {
            return;
        }

        foreach (var tile in Tiles)
        {
            tile.ReleaseHiddenStream();
        }
    }

    public Task ReleaseHiddenStreamsAsync()
    {
        if (_isShutDown || _isPageActive)
        {
            return Task.CompletedTask;
        }

        return Task.WhenAll(Tiles.Select(tile => tile.ReleaseHiddenStreamAsync()));
    }

    /// <summary>
    /// Places the camera on the first free tile of the open saved view; the view is saved as usual.
    /// </summary>
    public SavedViewAddResult AddCameraToOpenView(CameraReference camera)
    {
        var tiles = Tiles.Take(SelectedLayout.Count).ToList();

        if (tiles.Any(tile => Equals(_assignments.GetValueOrDefault(tile) ?? tile.Camera, camera)))
        {
            return SavedViewAddResult.AlreadyInView;
        }

        var target = tiles.FirstOrDefault(tile => !_assignments.ContainsKey(tile) && !tile.HasCamera && !HasPendingPlay(tile));

        if (target is null)
        {
            return SavedViewAddResult.ViewFull;
        }

        PlayOnTile(target, camera);

        return SavedViewAddResult.Added;
    }

    public void RemoveViewCamera(Guid? viewId, int index)
    {
        if (!Session.CanEditViews || ActiveSavedViewId != viewId || index < 0 || index >= Tiles.Count)
        {
            return;
        }

        var tile = Tiles[index];

        _assignments.Remove(tile);
        _emptySlots.Add(index);
        tile.Close();
        OnPropertyChanged(nameof(SelectedCamera));
    }

    internal async Task ShowGroupAsync(string key, IReadOnlyList<CameraReference> cameras)
    {
        RememberSavedView();

        ActiveSavedViewId = null;

        if (_isShutDown || (ActiveGroup == key && _restoringGroup))
        {
            return;
        }

        if (ActiveGroup == key)
        {
            _groupCameras = cameras.ToArray();

            await CheckGroupLayoutAsync();

            if (_isShutDown || ActiveGroup != key)
            {
                return;
            }

            FillGroupSlots();

            return;
        }

        RememberGroup();

        var version = ++_groupVersion;
        _restoringGroup = true;
        ActiveGroup = key;
        _groupCameras = cameras.ToArray();
        var saved = _configuration.Current.GroupLiveViews.GetValueOrDefault(key)?.Copy();

        try
        {
            // Invalidate old openings and clear their pictures before changing the grid geometry.
            ClearTiles();

            _emptySlots = saved?.EmptySlots.ToHashSet() ?? new();
            MaximizedTile = null;

            if (saved is not null)
            {
                SelectedLayout = GridLayoutOption.Find(saved.LayoutId, saved.LayoutCount);
            }

            await CheckGroupLayoutAsync();
            await _layoutChange;

            if (_isShutDown || version != _groupVersion)
            {
                return;
            }

            var slots = saved?.Cameras ?? cameras.Cast<CameraReference?>().ToList();
            var targets = Tiles.Select((_, index) => index < slots.Count ? slots[index] : null).ToList();
            var available = _groupCameras.Where(camera => _configuration.FindCamera(camera) is not null).ToArray();

            AssignTiles(GroupCameraPlacement.Fill(targets, available, _emptySlots));
            OnPropertyChanged(nameof(SelectedCamera));
            FillGroupSlots();

            SelectedTile = Tiles.FirstOrDefault();
        }
        catch (Exception exception)
        {
            DeviceOperationErrors.Report("Restoring group view", exception);
        }
        finally
        {
            if (version == _groupVersion)
            {
                _restoringGroup = false;
            }
        }
    }

    internal void SetIdle(bool idle)
    {
        if (idle && _isPageActive && !IsPaused && Tiles.Any(tile => tile.Camera is not null))
        {
            _autoPaused = true;
            SetPaused(true);
        }
        else if (!idle && _autoPaused)
        {
            _autoPaused = false;
            SetPaused(false);
        }
    }

    [RelayCommand]
    private void ShowVideoOnly()
    {
        IsVideoOnly = true;
    }

    private void OnResizeStreamTick(object? sender, EventArgs e)
    {
        _resizeStreamTimer.Stop();
        RefreshStreams();
    }

    private void RememberGroup()
    {
        if (ActiveGroup is null || _restoringGroup)
        {
            return;
        }

        _configuration.Current.GroupLiveViews[ActiveGroup] = new GroupLiveView
        {
            LayoutId = SelectedLayout.Id,
            LayoutCount = SelectedLayout.Count,
            EmptySlots = _emptySlots.ToHashSet(),
            Cameras = Tiles.Take(SelectedLayout.Count)
                .Select(tile => _assignments.GetValueOrDefault(tile) ?? tile.Camera).ToList()
        };

        _ = SaveGroupViewsAsync();
    }

    private GroupLiveView CaptureView()
    {
        return new()
        {
            LayoutId = SelectedLayout.Id,
            LayoutCount = SelectedLayout.Count,
            EmptySlots = _emptySlots.ToHashSet(),
            Cameras = Enumerable.Range(0, SelectedLayout.Count).Select(index => index < Tiles.Count
                ? _assignments.GetValueOrDefault(Tiles[index]) ?? Tiles[index].Camera : null).ToList()
        };
    }

    private void RememberSavedView()
    {
        // Without the permission an open view can still be rearranged, but the change is not kept.
        if (_isShutDown || _restoringGroup || _assigningTiles || !Session.CanEditViews)
        {
            return;
        }

        var view = _configuration.Current.Views.FirstOrDefault(candidate => candidate.Id == ActiveSavedViewId);

        if (view is null)
        {
            return;
        }

        var maximized = MaximizedTile is { } tile && tile.Index < SelectedLayout.Count ? (int?)tile.Index : null;

        if (SavedViewChanges.Apply(view, CaptureView(), maximized))
        {
            _ = SaveGroupViewsAsync();
        }
    }

    /// <summary>
    /// Creates an empty view in the current grid layout and opens it, ready for cameras dragged from the tree.
    /// </summary>
    [RelayCommand]
    private async Task AddNewViewAsync()
    {
        if (_isShutDown || _restoringGroup || !Session.CanEditViews)
        {
            return;
        }

        var name = await _dialogs.PromptTextAsync(Localizer.Text("Views_AddNew"), Localizer.Text("Views_NamePrompt"),
            Localizer.Format("Views_DefaultName", _configuration.Current.Views.Count + 1));

        if (string.IsNullOrWhiteSpace(name) || _isShutDown)
        {
            return;
        }

        var count = SelectedLayout.Count;
        var view = new SavedCameraView
        {
            Name = name.Trim(),
            Layout = new GroupLiveView
            {
                LayoutId = SelectedLayout.Id,
                LayoutCount = count,
                Cameras = Enumerable.Repeat<CameraReference?>(null, count).ToList(),
                EmptySlots = Enumerable.Range(0, count).ToHashSet()
            }
        };

        _configuration.Current.Views.Add(view);
        await _configuration.SaveAsync();
        await ShowSavedViewAsync(view.Id);
    }

    private async Task SaveGroupViewsAsync()
    {
        try
        {
            await _configuration.SaveAsync();
        }
        catch (Exception exception)
        {
            DeviceOperationErrors.Report("Saving group views", exception);
        }
    }

    private void FillGroupSlots()
    {
        if (_isShutDown || ActiveGroup is null)
        {
            return;
        }

        var current = Tiles.Select(tile => _assignments.GetValueOrDefault(tile) ?? tile.Camera).ToArray();
        var cameras = _groupCameras.Where(camera => _configuration.FindCamera(camera) is not null).ToArray();
        var filled = GroupCameraPlacement.Fill(current, cameras, _emptySlots);

        if (!current.SequenceEqual(filled))
        {
            AssignTiles(filled);
        }
    }

    private async Task CheckGroupLayoutAsync()
    {
        if (_isShutDown || ActiveGroup is null || _checkingGroupLayout)
        {
            return;
        }

        var cameraCount = _groupCameras.Distinct().Count(camera => _configuration.FindCamera(camera) is not null);
        var layout = SelectedLayout;
        var suggested = GroupLayoutCapacity.Suggest(_configuration.Current.Settings, layout, cameraCount);

        if (suggested is null)
        {
            return;
        }

        if (suggested.Count <= layout.Count)
        {
            _statusBar.Message = Localizer.Format("Live_GroupLayoutCapacityMaximum", cameraCount, layout.Count);

            return;
        }

        var version = _groupVersion;
        var key = ActiveGroup;
        _checkingGroupLayout = true;

        try
        {
            var accepted = await _dialogs.ConfirmAsync(Localizer.Text("Live_GroupLayoutCapacityTitle"),
                Localizer.Format("Live_GroupLayoutCapacityConfirm", cameraCount, layout.Count, suggested.Count));

            if (accepted && !_isShutDown && version == _groupVersion && key == ActiveGroup
                && ReferenceEquals(layout, SelectedLayout) && _configuration.Current.Settings.WarnWhenGroupExceedsLayout)
            {
                SelectedLayout = suggested;

                await _layoutChange;
            }
        }
        finally
        {
            _checkingGroupLayout = false;
        }
    }

    private async void CheckCurrentGroupLayout()
    {
        try
        {
            await CheckGroupLayoutAsync();
        }
        catch (Exception exception)
        {
            DeviceOperationErrors.Report("Checking group layout capacity", exception);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Shutdown();

        try
        {
            await _layoutChange;
            await Task.WhenAll(_clientOpenings);
        }
        catch (Exception exception)
        {
            UnhandledExceptionLogger.Log("Finishing camera operations", exception);
        }

        var tiles = Tiles.ToArray();

        foreach (var tile in tiles)
        {
            tile.Dispose();
        }

        await Task.WhenAll(tiles.Select(tile => tile.Disposal));
        Tiles.Clear();
    }

    [RelayCommand]
    private void CloseAll()
    {
        foreach (var tile in Tiles)
        {
            _emptySlots.Add(tile.Index);
        }

        ClearTiles();
        RememberSavedView();
    }

    /// <summary>
    /// Shows the given camera on each tile (null closes it). A tile already showing its camera keeps
    /// the open stream instead of reconnecting.
    /// </summary>
    private void AssignTiles(IReadOnlyList<CameraReference?> cameras)
    {
        _assigningTiles = true;

        try
        {
            AssignTilesCore(cameras);
        }
        finally
        {
            _assigningTiles = false;
        }

        RememberSavedView();
    }

    private void AssignTilesCore(IReadOnlyList<CameraReference?> cameras)
    {
        _assignments.Clear();

        for (var index = 0; index < Tiles.Count; index++)
        {
            var tile = Tiles[index];
            var camera = index < cameras.Count ? cameras[index] : null;

            if (camera is null)
            {
                tile.Close();
            }
            else if (Equals(tile.Camera, camera) && !HasPendingPlay(tile))
            {
                _assignments[tile] = camera;

                _emptySlots.Remove(tile.Index);
            }
            else
            {
                PlayOnTile(tile, camera);
            }
        }
    }

    private void UpdateTileVisibility()
    {
        foreach (var tile in Tiles)
        {
            tile.IsZoomEnabled = Tiles.Count == 1 || ReferenceEquals(tile, MaximizedTile);
            tile.IsVisibleInGrid = _isPageActive && !IsPaused && (MaximizedTile is null || ReferenceEquals(tile, MaximizedTile));
        }
    }

    [RelayCommand]
    private void TogglePause()
    {
        _autoPaused = false;
        SetPaused(!IsPaused);
    }

    private void SetPaused(bool paused)
    {
        if (_isShutDown || !SetProperty(ref _isPaused, paused, nameof(IsPaused)))
        {
            return;
        }

        UpdateTileVisibility();

        if (!paused)
        {
            return;
        }

        foreach (var tile in Tiles)
        {
            tile.ReleaseHiddenStream();
        }
    }

    private void ClearTiles()
    {
        _assignments.Clear();

        foreach (var tile in Tiles)
        {
            tile.Close();
        }

        OnPropertyChanged(nameof(SelectedCamera));
    }

    [RelayCommand(CanExecute = nameof(HasSelectedTile))]
    private void CloseSelected()
    {
        if (SelectedTile is not null)
        {
            _assignments.Remove(SelectedTile);
            _emptySlots.Add(SelectedTile.Index);
        }

        SelectedTile?.Close();
        RememberSavedView();
        OnPropertyChanged(nameof(SelectedCamera));
    }

    [RelayCommand(CanExecute = nameof(HasSelectedTile))]
    private void ToggleAudio()
    {
        var selected = SelectedTile;

        if (selected is null)
        {
            return;
        }

        var enable = !selected.IsAudioEnabled;

        foreach (var tile in Tiles)
        {
            tile.IsAudioEnabled = false;
        }

        selected.IsAudioEnabled = enable;
        _statusBar.Message = enable ? Localizer.Format("Live_AudioOn", selected.Number) : Localizer.Text("Live_AudioOff");
    }

    [RelayCommand(CanExecute = nameof(HasSelectedTile))]
    private async Task TakeSnapshotAsync()
    {
        var tile = SelectedTile;

        if (tile is null || tile.Status != TileStatus.Playing)
        {
            _statusBar.Message = Localizer.Text("Live_SnapshotNeedsStream");

            return;
        }

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "NovaVMS");

        var invalidCharacters = Path.GetInvalidFileNameChars();
        var safeName = string.Concat((tile.CameraName ?? "camera").Select(character => invalidCharacters.Contains(character) ? '_' : character));
        var filePath = Path.Combine(directory, $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.png");

        try
        {
            _statusBar.Message = await tile.TakeSnapshotAsync(filePath)
                ? Localizer.Format("Live_SnapshotSaved", filePath)
                : Localizer.Text("Live_SnapshotFailed");
        }
        catch (Exception exception) when (DeviceFailure.IsExpected(exception))
        {
            _statusBar.Message = DeviceOperationErrors.Report("Camera snapshot", exception);
        }
    }

    [RelayCommand]
    private async Task ToggleTileTitlesAsync()
    {
        _configuration.Current.Settings.ShowTileTitles = !ShowTileTitles;

        await _configuration.SaveAsync();
    }

    private bool HasSelectedTile()
    {
        return SelectedTile is not null;
    }

    private bool IsShowing(IReadOnlyList<CameraReference> cameras)
    {
        if (MaximizedTile is not null)
        {
            return false;
        }

        for (var index = 0; index < Tiles.Count; index++)
        {
            var expected = index < cameras.Count ? cameras[index] : null;

            if (!Equals(Tiles[index].Camera, expected))
            {
                return false;
            }
        }

        return true;
    }

    partial void OnSelectedLayoutChanged(GridLayoutOption value)
    {
        MaximizedTile = null;

        ApplyLayout(value);
        RememberSavedView();

        if (!_restoringGroup)
        {
            RememberDefaultLayout(value);
            CheckCurrentGroupLayout();
        }
    }

    private void RememberDefaultLayout(GridLayoutOption layout)
    {
        if (_isShutDown)
        {
            return;
        }

        var settings = _configuration.Current.Settings;

        if (settings.DefaultLayoutId == layout.Id && settings.DefaultLayoutCount == layout.Count)
        {
            return;
        }

        settings.DefaultLayoutId = layout.Id;
        settings.DefaultLayoutCount = layout.Count;

        _ = SaveDefaultLayoutAsync();
    }

    private async Task SaveDefaultLayoutAsync()
    {
        try
        {
            await _configuration.SaveAsync();
        }
        catch (Exception exception)
        {
            DeviceOperationErrors.Report("Saving default camera layout", exception);
        }
    }

    partial void OnSelectedTileChanged(VideoTileViewModel? oldValue, VideoTileViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }
    }

    partial void OnMaximizedTileChanged(VideoTileViewModel? oldValue, VideoTileViewModel? newValue)
    {
        UpdateTileVisibility();

        Rows = newValue is null ? SelectedLayout.Rows : 1;
        Columns = newValue is null ? SelectedLayout.Columns : 1;

        // A maximized tile switches to the main stream and returns to the grid stream when restored.
        RefreshStreams();
        RememberSavedView();
    }

    partial void OnShowTileTitlesChanged(bool value)
    {
        foreach (var tile in Tiles)
        {
            tile.ShowTitle = value;
        }
    }

    private async void ApplyLayout(GridLayoutOption layout)
    {
        var version = ++_layoutVersion;
        var previous = _layoutChange;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _layoutChange = completion.Task;

        try
        {
            await previous;

            if (_isShutDown || version != _layoutVersion)
            {
                return;
            }

            MaximizedTile = null;

            // Removed tiles stop their players in parallel; each one waits for its own native stop.
            var removed = Tiles.Skip(layout.Count).ToList();

            foreach (var tile in removed)
            {
                tile.Dispose();
            }

            await Task.WhenAll(removed.Select(tile => tile.Disposal));

            foreach (var tile in removed)
            {
                Tiles.Remove(tile);
                _assignments.Remove(tile);
                _pendingPlayRequests.Remove(tile);

                if (ReferenceEquals(SelectedTile, tile))
                {
                    SelectedTile = null;
                }
            }

            if (_isShutDown || version != _layoutVersion)
            {
                return;
            }

            while (Tiles.Count < layout.Count)
            {
                Tiles.Add(new VideoTileViewModel(_libVlc, Tiles.Count, this)
                {
                    ShowTitle = ShowTileTitles,
                    HiddenStreamTimeout = HiddenStreamTimeout,
                    IsVisibleInGrid = _isPageActive && !IsPaused
                });
            }

            UpdateTileVisibility();
            Rows = layout.Rows;
            Columns = layout.Columns;
            SelectedTile ??= Tiles.FirstOrDefault();

            RefreshStreams();

            if (!_restoringGroup)
            {
                FillGroupSlots();
            }
        }
        catch (Exception exception)
        {
            DeviceOperationErrors.Report("Changing camera layout", exception);
        }
        finally
        {
            completion.TrySetResult();

            if (version == _layoutVersion)
            {
                RememberSavedView();
            }
        }
    }

    /// <summary>
    /// Reopens tiles whose current stream does not match the split or the maximized state.
    /// </summary>
    private void RefreshStreams()
    {
        if (_isShutDown)
        {
            return;
        }

        foreach (var tile in Tiles.ToList())
        {
            if (tile.Camera is not null && tile.ActiveStreamType != ResolveStreamType(tile))
            {
                PlayOnTile(tile, tile.Camera);
            }
        }
    }

    private StreamType ResolveStreamType(VideoTileViewModel tile)
    {
        return _configuration.Current.Settings.GetLiveStreamType(tile.VideoHeight,
            Tiles.Count == 1 || ReferenceEquals(tile, MaximizedTile));
    }

    private bool HasPendingPlay(VideoTileViewModel tile)
    {
        return _pendingPlayRequests.TryGetValue(tile, out var version)
            && version == tile.PlayRequestVersion;
    }

    private void PlayOnTile(VideoTileViewModel tile, CameraReference reference)
    {
        tile.ShowLoading();

        _assignments[tile] = reference;

        _emptySlots.Remove(tile.Index);
        RememberSavedView();
        _clientOpenings.RemoveAll(task => task.IsCompleted);
        _clientOpenings.Add(PlayOnTileAsync(tile, reference));
    }

    private async Task PlayOnTileAsync(VideoTileViewModel tile, CameraReference reference)
    {
        if (_isShutDown)
        {
            return;
        }

        var camera = _configuration.FindCamera(reference);

        if (camera is null)
        {
            tile.Close();

            return;
        }

        var requestVersion = tile.ReservePlayRequest();
        _pendingPlayRequests[tile] = requestVersion;
        // Capture UI-owned state before starting an independent worker for this tile.
        var streamType = ResolveStreamType(tile);
        var device = camera.Device.ForHost(camera.Device.Host);

        try
        {
            var source = await LiveSourceLoader.OpenAsync(_clientFactory, device,
                camera.Channel.Number, streamType, _lifetime.Token);

            if (_isShutDown || tile.PlayRequestVersion != requestVersion || !Tiles.Contains(tile)
                || !ReferenceEquals(_configuration.FindCamera(reference)?.Device, camera.Device))
            {
                return;
            }

            if (streamType != ResolveStreamType(tile))
            {
                PlayOnTile(tile, reference);

                return;
            }

            var request = new TilePlayRequest(
                source,
                streamType,
                camera.Device.Username,
                camera.Device.Password,
                _configuration.Current.Settings.GetNetworkCachingMs(streamType),
                camera.Channel.MainAspectRatio,
                _configuration.Current.Settings.GetMaxFrameRate(streamType));

            tile.Play(reference, camera.FullName, request);
        }
        catch (OperationCanceledException) when (_isShutDown)
        {
        }
        catch (Exception exception) when (DeviceFailure.IsExpected(exception))
        {
            if (_isShutDown || tile.PlayRequestVersion != requestVersion)
            {
                return;
            }

            tile.Close();

            _statusBar.Message = DeviceOperationErrors.Report($"Opening camera: {camera.FullName}", exception);
        }
        finally
        {
            if (_pendingPlayRequests.TryGetValue(tile, out var pending) && pending == requestVersion)
            {
                _pendingPlayRequests.Remove(tile);
            }
        }

        if (ReferenceEquals(tile, SelectedTile))
        {
            OnPropertyChanged(nameof(SelectedCamera));
        }
    }

    private void OnConfigurationChanged(object? sender, EventArgs e)
    {
        if (ActiveSavedViewId is { } viewId && !_configuration.Current.Views.Any(view => view.Id == viewId))
        {
            ActiveSavedViewId = null;
        }

        OnPropertyChanged(nameof(ActiveSavedViewName));

        ShowTileTitles = _configuration.Current.Settings.ShowTileTitles;

        foreach (var tile in Tiles)
        {
            tile.HiddenStreamTimeout = HiddenStreamTimeout;

            if (tile.Camera is not null && _configuration.FindCamera(tile.Camera) is null)
            {
                tile.Close();
            }
            else
            {
                tile.ApplyDisplayAspectRatio();
            }
        }

        RefreshTileNames();
        RefreshStreams();
        OnPropertyChanged(nameof(SelectedCamera));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // Channels without a name are shown under a translated default name.
        RefreshTileNames();
        OnPropertyChanged(nameof(SelectedCamera));
    }

    private void RefreshTileNames()
    {
        foreach (var tile in Tiles)
        {
            if (tile.Camera is null)
            {
                continue;
            }

            var camera = _configuration.FindCamera(tile.Camera);

            if (camera is not null)
            {
                tile.Rename(camera.FullName);
            }
        }
    }
}

