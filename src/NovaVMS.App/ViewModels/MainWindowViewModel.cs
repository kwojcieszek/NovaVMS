using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovaVMS.App.Models;
using NovaVMS.App.Services;
using NovaVMS.Core.Abstractions;
using NovaVMS.Core.Exceptions;
using NovaVMS.Core.Models;
using NovaVMS.Presentation.Localization;
using NovaVMS.Presentation.Models;
using NovaVMS.Presentation.Services;
using NovaVMS.Presentation.ViewModels;

namespace NovaVMS.App.ViewModels;

/// <summary>
/// Main window: resource tree, live view, playback and PTZ.
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase
{
    private static readonly TimeSpan SettingsUploadShutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConnectionShutdownTimeout = TimeSpan.FromSeconds(10);

    private readonly ConfigurationService _configuration;
    private readonly AutoPauseController _autoPause = new();
    private readonly DeviceSyncService _sync;
    private readonly IDeviceReachability _reachability;
    private Task _availabilityMonitor = Task.CompletedTask;
    private readonly SettingsSyncService _settingsSync;
    private readonly Func<SettingsWindowViewModel> _settingsFactory;
    private readonly IDialogService _dialogs;
    private readonly LocalSettingsService _localSettings;

    // Cancelled when the window closes so background work does not outlive the UI.
    private readonly CancellationTokenSource _lifetime = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLivePage))]
    [NotifyPropertyChangedFor(nameof(IsPlaybackPage))]
    private AppPage _currentPage = AppPage.Live;

    private bool _isStartupFinished;

    public ResourceTreeViewModel Tree { get; }

    public LiveViewViewModel Live { get; }

    public PlaybackWorkspaceViewModel Playback { get; }

    public PtzViewModel Ptz { get; }

    public StatusBarService StatusBar { get; }
    public ApplicationUpdateService Updates { get; }
    public UserSessionService Session { get; }

    public bool IsLivePage => CurrentPage == AppPage.Live;

    public bool IsPlaybackPage => CurrentPage == AppPage.Playback;

    /// <summary>
    /// Raised when nobody logs in, so the application closes.
    /// </summary>
    public event EventHandler? ExitRequested;

    /// <summary>
    /// Raised once the start window can close: before the login window, or once the first view is shown.
    /// Devices keep connecting afterwards, reported in the status bar.
    /// </summary>
    public event EventHandler? StartupFinished;

    public MainWindowViewModel(
        ConfigurationService configuration,
        DeviceSyncService sync,
        IDeviceReachability reachability,
        SettingsSyncService settingsSync,
        Func<SettingsWindowViewModel> settingsFactory,
        ResourceTreeViewModel tree,
        LiveViewViewModel live,
        PlaybackWorkspaceViewModel playback,
        PtzViewModel ptz,
        StatusBarService statusBar,
        ApplicationUpdateService updates,
        UserSessionService session,
        IDialogService dialogs,
        LocalSettingsService localSettings)
    {
        _configuration = configuration;
        _sync = sync;
        _reachability = reachability;
        _settingsSync = settingsSync;
        _settingsFactory = settingsFactory;
        _dialogs = dialogs;
        _localSettings = localSettings;
        Session = session;

        Session.Changed += OnSessionChanged;

        Tree = tree;
        Live = live;
        Playback = playback;
        Ptz = ptz;
        StatusBar = statusBar;
        Updates = updates;

        Tree.ActiveViewId = localSettings.Current.ActiveViewId;

        Tree.PropertyChanged += OnTreePropertyChanged;
        Tree.AddToActiveViewRequested += OnTreeAddToActiveViewRequested;
        Tree.OpenRequested += OnTreeOpenRequested;
        Tree.NewViewRequested += OnTreeNewViewRequested;
        Tree.ViewCameraRemoved += (_, camera) => Live.RemoveViewCamera(camera.ParentViewId, camera.ViewSlotIndex);
        Tree.ResetViewRequested += OnTreeResetViewRequested;
        Tree.GroupContentChanged += OnTreeGroupContentChanged;
        Live.PropertyChanged += OnLivePropertyChanged;
        Playback.RecordingOpening += OnPlaybackRecordingOpening;
    }

    public SettingsWindowViewModel? CreateSettings()
    {
        return Session.CanOpenSettings ? _settingsFactory() : null;
    }

    /// <summary>
    /// Stops streams and background work. Called while the main window is closing,
    /// before native video surfaces are destroyed.
    /// </summary>
    public void PrepareShutdown()
    {
        if (!_lifetime.IsCancellationRequested)
        {
            _lifetime.Cancel();
        }

        Live.Shutdown();
        Playback.Shutdown();
    }

    /// <summary>
    /// Drains device calls and releases media players while their native surfaces still exist.
    /// </summary>
    /// <returns>False when the connections did not close in time and are still being released.</returns>
    public async Task<bool> CompleteShutdownAsync()
    {
        PrepareShutdown();

        var synchronization = Task.WhenAll(_sync.ShutdownAsync(), _availabilityMonitor);

        Ptz.Dispose();
        Live.Dispose();
        Playback.Dispose();

        var connections = Task.WhenAll(Live.Disposal, Playback.Disposal, Ptz.Disposal, synchronization);
        var released = await WaitForConnectionsAsync(connections);

        // The configuration is saved even when a connection never closes.
        await _configuration.FlushAsync();
        // Send changes still waiting for the automatic upload, without holding the exit on an unreachable database.
        await Task.WhenAny(_settingsSync.FlushAsync(), Task.Delay(SettingsUploadShutdownTimeout));

        return released;
    }

    internal void UpdateInactivity(TimeSpan elapsed)
    {
        ApplyAutoPause(_autoPause.OnTick(_configuration.Current.Settings, elapsed));
    }

    internal void OnActivity(double mouseDistance, bool keyPressed)
    {
        ApplyAutoPause(_autoPause.OnActivity(_configuration.Current.Settings, mouseDistance, keyPressed));
    }

    private void ApplyAutoPause(AutoPauseAction action)
    {
        if (action == AutoPauseAction.None)
        {
            return;
        }

        if (IsLivePage)
        {
            Live.SetIdle(action == AutoPauseAction.Pause);
        }
        else if (IsPlaybackPage)
        {
            Playback.SetIdle(action == AutoPauseAction.Pause);

            if (action == AutoPauseAction.Resume && Playback.IsPaused && Playback.TogglePauseCommand.IsRunning)
            {
                return;
            }
        }

        _autoPause.ResumeHandled();
    }

    private static async Task<bool> WaitForConnectionsAsync(Task connections)
    {
        // An unresponsive device or a stuck native stop must not hold the exit forever.
        var finished = await Task.WhenAny(connections, Task.Delay(ConnectionShutdownTimeout));

        if (finished != connections)
        {
            return false;
        }

        await connections;

        return true;
    }

    private void FinishStartup()
    {
        if (_isStartupFinished)
        {
            return;
        }

        _isStartupFinished = true;

        StartupFinished?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        try
        {
            await _configuration.LoadAsync();

            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            // A newer version from the settings database is applied before devices connect.
            await _settingsSync.StartAsync(announceCheck: true);

            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            // Users come from the configuration, so the login follows the newest synchronized version.
            if (!Session.TryAutoLogin())
            {
                FinishStartup();

                if (!await _dialogs.LoginAsync(Session, string.Empty))
                {
                    ExitRequested?.Invoke(this, EventArgs.Empty);

                    return;
                }
            }

            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            Updates.Start();
            Live.ApplyDefaultLayout();

            var views = _configuration.Current.Views;

            if ((views.FirstOrDefault(view => view.Id == Tree.ActiveViewId) ?? views.FirstOrDefault()) is { } startView)
            {
                await OpenSavedViewAsync(startView.Id);
            }
        }
        finally
        {
            // The start window never outlives a failed start.
            FinishStartup();
        }

        _availabilityMonitor = _sync.MonitorAvailabilityAsync(_reachability, _lifetime.Token);
        var deviceCount = _configuration.Current.Devices.Count;

        if (deviceCount == 0)
        {
            StatusBar.Message = Localizer.Text("Main_NoDevices");

            return;
        }

        StatusBar.Message = Localizer.Text("Main_Connecting");

        try
        {
            var online = await _sync.SyncAllAsync(_lifetime.Token);
            StatusBar.Message = Localizer.Format("Main_DevicesOnline", online, deviceCount);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // The application is closing.
        }
        catch (Exception exception) when (DeviceFailure.IsExpected(exception))
        {
            StatusBar.Message = DeviceOperationErrors.Report("Initial device synchronization", exception);
        }
    }

    [RelayCommand]
    private void ShowLive()
    {
        CurrentPage = AppPage.Live;
    }

    [RelayCommand]
    private void ShowPlayback()
    {
        if (Session.CanPlayback)
        {
            CurrentPage = AppPage.Playback;
        }
    }

    /// <summary>
    /// Ends the session and asks for a login again. Live streams are released while nobody is logged in;
    /// views and groups stay as they are.
    /// </summary>
    [RelayCommand]
    private async Task LogoutAsync()
    {
        var userName = Session.UserName;
        Live.IsVideoOnly = false;

        Live.SetPageActive(false);
        Session.Logout();

        if (!await _dialogs.LoginAsync(Session, userName))
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);

            return;
        }

        Live.SetPageActive(IsLivePage);

        StatusBar.Message = Localizer.Format("Login_LoggedIn", Session.UserName);
    }

    [RelayCommand]
    private async Task ToggleAutoLoginAsync()
    {
        try
        {
            await Session.SetAutoLoginAsync(!Session.IsAutoLogin);

            StatusBar.Message = Localizer.Text(Session.IsAutoLogin ? "Login_AutoLoginOn" : "Login_AutoLoginOff");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusBar.Message = Localizer.Format("General_SaveFailed", exception.Message);
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        // Permissions may be withdrawn while a page that needs them is open.
        if (IsPlaybackPage && !Session.CanPlayback)
        {
            CurrentPage = AppPage.Live;
        }

        Ptz.SetTarget(Session.CanControlPtz ? Live.SelectedCamera : null);
    }

    [RelayCommand]
    private async Task CycleThemeAsync()
    {
        // The theme is a general setting shared through the configuration.
        if (!Session.CanEditGeneralSettings)
        {
            return;
        }

        var settings = _configuration.Current.Settings;
        settings.Theme = settings.Theme switch
        {
            ThemeMode.System => ThemeMode.Light,
            ThemeMode.Light => ThemeMode.Dark,
            _ => ThemeMode.System
        };

        await _configuration.SaveAsync();

        StatusBar.Message = Localizer.Format("Main_ThemeChanged", ThemeOption.Find(settings.Theme).Label);
    }

    [RelayCommand]
    private void OpenSelected()
    {
        Open(Tree.SelectedNode);
    }

    /// <summary>
    /// Shows the whole group in the live view grid. Used when a group is clicked in the tree.
    /// </summary>
    [RelayCommand]
    private void ShowGroup(ResourceGroupNodeViewModel? group)
    {
        if (group is not null && (IsLivePage || IsPlaybackPage))
        {
            Open(group);
        }
    }

    private void Open(ResourceNodeViewModel? node)
    {
        switch (node)
        {
            case CameraNodeViewModel camera when IsPlaybackPage:
                {
                    Playback.SetCamera(camera.Reference);
                    break;
                }
            case CameraNodeViewModel camera:
                {
                    Live.OpenCamera(camera.Reference);
                    break;
                }
            case ResourceGroupNodeViewModel { IsViewsFolder: true }:
                break;
            case ResourceGroupNodeViewModel group when IsPlaybackPage:
                {
                    Playback.SetCameras(Tree.GetCameras(group));
                    break;
                }
            case ResourceGroupNodeViewModel { IsSavedView: true, Id: { } viewId } when IsLivePage:
                _ = OpenSavedViewAsync(viewId);
                break;
            case ResourceGroupNodeViewModel group when IsLivePage:
                {
                    var cameras = Tree.GetCameras(group);

                    if (cameras.Count == 0)
                    {
                        StatusBar.Message = Localizer.Format("Main_GroupEmpty", group.Name);
                        break;
                    }

                    Live.ShowGroup(group.ViewKey, cameras);

                    StatusBar.Message = Localizer.Format("Main_ShowingGroup", group.Name, cameras.Count);
                    break;
                }
        }
    }

    partial void OnCurrentPageChanged(AppPage value)
    {
        // Live streams behind the playback page are released after the tiles' grace period.
        Live.SetPageActive(value == AppPage.Live);

        if (value != AppPage.Playback && Playback.StopCommand.CanExecute(null))
        {
            Playback.StopCommand.Execute(null);
        }
    }

    private async Task OpenSavedViewAsync(Guid id)
    {
        try
        {
            await Live.ShowSavedViewAsync(id);
        }
        catch (Exception exception)
        {
            StatusBar.Message = DeviceOperationErrors.Report("Opening saved view", exception);
        }
    }

    private void OnTreeOpenRequested(object? sender, ResourceNodeViewModel node)
    {
        if (!IsPlaybackPage)
        {
            CurrentPage = AppPage.Live;
        }

        Open(node);
    }

    private void OnTreeNewViewRequested(object? sender, EventArgs e)
    {
        if (!Session.CanEditViews)
        {
            return;
        }

        CurrentPage = AppPage.Live;

        Live.AddNewViewCommand.Execute(null);
    }

    private void OnTreeResetViewRequested(object? sender, ResourceGroupNodeViewModel group)
    {
        Live.ResetGroupView(group.ViewKey, Tree.GetCameras(group));

        StatusBar.Message = Localizer.Format("Main_GroupViewReset", group.Name);
    }

    private void OnTreeGroupContentChanged(object? sender, GroupContentChangedEventArgs e)
    {
        // A remembered placement no longer matches a group whose cameras changed.
        Live.ResetGroupView(e.ViewKey, e.Cameras);
    }

    private void OnTreePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ResourceTreeViewModel.ActiveViewId))
        {
            _ = SaveActiveViewAsync();

            return;
        }

        if (e.PropertyName != nameof(ResourceTreeViewModel.SelectedNode))
        {
            return;
        }

        if (IsPlaybackPage && Tree.SelectedNode is CameraNodeViewModel camera)
        {
            Playback.SetCamera(camera.Reference);
        }
    }

    private async Task SaveActiveViewAsync()
    {
        var view = _configuration.Current.Views.FirstOrDefault(candidate => candidate.Id == Tree.ActiveViewId);

        if (view is null || _localSettings.Current.ActiveViewId == view.Id)
        {
            return;
        }

        _localSettings.Current.ActiveViewId = view.Id;
        StatusBar.Message = Localizer.Format("Views_ActiveSet", view.Name);

        try
        {
            await _localSettings.SaveAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusBar.Message = Localizer.Format("General_SaveFailed", exception.Message);
        }
    }

    private async void OnTreeAddToActiveViewRequested(object? sender, CameraNodeViewModel camera)
    {
        try
        {
            await AddToActiveViewAsync(camera);
        }
        catch (Exception exception)
        {
            StatusBar.Message = DeviceOperationErrors.Report("Adding camera to active view", exception);
        }
    }

    private async Task AddToActiveViewAsync(CameraNodeViewModel camera)
    {
        var view = _configuration.Current.Views.FirstOrDefault(candidate => candidate.Id == Tree.ActiveViewId);

        if (view is null || !Session.CanEditViews)
        {
            return;
        }

        // An open view is changed through its tiles, which save it; otherwise the configuration is edited directly.
        var isOpen = Live.ActiveSavedViewId == view.Id;
        var result = isOpen ? Live.AddCameraToOpenView(camera.Reference) : SavedViewChanges.AddCamera(view, camera.Reference);

        if (result == SavedViewAddResult.Added && !isOpen)
        {
            await _configuration.SaveAsync();
        }

        StatusBar.Message = result switch
        {
            SavedViewAddResult.Added => Localizer.Format("Views_CameraAdded", camera.Name, view.Name),
            SavedViewAddResult.AlreadyInView => Localizer.Format("Views_CameraAlreadyInView", camera.Name, view.Name),
            _ => Localizer.Format("Views_ViewFull", view.Name)
        };
    }

    private void OnPlaybackRecordingOpening(object? sender, RecordingOpeningEventArgs e)
    {
        // Live streams kept for a quick return to the live page would compete with the recording
        // for the recorder's bandwidth limit.
        e.WaitFor(Live.ReleaseHiddenStreamsAsync());
    }

    private void OnLivePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveViewViewModel.ActiveGroup) or nameof(LiveViewViewModel.ActiveSavedViewId))
        {
            Tree.SetActiveLiveView(Live.ActiveGroup, Live.ActiveSavedViewId);
        }

        if (e.PropertyName == nameof(LiveViewViewModel.SelectedCamera))
        {
            Ptz.SetTarget(Session.CanControlPtz ? Live.SelectedCamera : null);
        }
    }
}
