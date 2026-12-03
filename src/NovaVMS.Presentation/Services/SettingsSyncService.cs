using System.Security.Cryptography;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using NovaVMS.Core.Abstractions;
using NovaVMS.Core.Exceptions;
using NovaVMS.Core.Models;
using NovaVMS.Presentation.Localization;

namespace NovaVMS.Presentation.Services;

/// <summary>
/// Keeps the configuration in the shared settings database for the desktop and the mobile application: sends local
/// changes, periodically applies newer versions sent from other installations and restores archived versions.
/// Used on the interface thread; database operations run one at a time.
/// </summary>
public sealed partial class SettingsSyncService : ObservableObject, IDisposable
{
    public const int MinCheckIntervalMinutes = 1;
    public const int MaxCheckIntervalMinutes = 1440;

    private static readonly TimeSpan UploadDelay = TimeSpan.FromSeconds(5);

    private readonly ISynchronizedConfiguration _configuration;
    private readonly ISettingsSyncOptionsStore _optionsStore;
    private readonly IRemoteSettingsStoreFactory _storeFactory;
    private readonly Action<string, Exception>? _logError;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly UiTimer _checkTimer = new();
    private readonly UiTimer _uploadTimer = new() { Interval = UploadDelay };
    private SettingsSyncOptions _options = new();
    private IRemoteSettingsStore? _store;

    // Incremented by every local save, so an upload knows whether newer changes arrived meanwhile.
    private int _localChangeCount;

    private bool _uploadPending;
    private bool _isDisposed;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public bool IsActive => _options.Enabled && _options.IsComplete;

    public Guid InstanceId => _options.InstanceId;

    public long LastKnownVersionId => _options.LastKnownVersionId;

    /// <summary>
    /// Raised after the list of versions in the database may have changed.
    /// </summary>
    public event EventHandler? VersionsChanged;

    /// <summary>
    /// Raised with a message worth showing in the application status bar.
    /// </summary>
    public event EventHandler<string>? Notified;

    /// <param name="configuration">Configuration of the application.</param>
    /// <param name="optionsStore">Connection settings of this installation.</param>
    /// <param name="storeFactory">Creates the connection to the settings database.</param>
    /// <param name="logError">Writes failures to the application log; null when the application keeps none.</param>
    public SettingsSyncService(
        ISynchronizedConfiguration configuration,
        ISettingsSyncOptionsStore optionsStore,
        IRemoteSettingsStoreFactory storeFactory,
        Action<string, Exception>? logError = null)
    {
        _configuration = configuration;
        _optionsStore = optionsStore;
        _storeFactory = storeFactory;
        _logError = logError;

        _checkTimer.Tick += OnCheckTimerTick;
        _uploadTimer.Tick += OnUploadTimerTick;
        _configuration.Saved += OnConfigurationSaved;
    }

    public SettingsSyncOptions GetOptions()
    {
        return _options.Copy();
    }

    /// <summary>
    /// Loads the connection and, when automatic checking is on, applies a newer version.
    /// </summary>
    /// <param name="announceCheck">Reports the start-up check in the status bar; otherwise only a received version or an error is reported.</param>
    public async Task StartAsync(bool announceCheck = false)
    {
        try
        {
            _options = await _optionsStore.LoadAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            _logError?.Invoke("Loading settings database connection", exception);

            StatusText = Localizer.Format("Sync_LoadFailed", exception.Message);

            return;
        }

        ApplySchedule();

        if (!IsActive || !_options.AutoCheck)
        {
            return;
        }

        if (announceCheck)
        {
            Notified?.Invoke(this, Localizer.Text("Sync_Checking"));
        }

        await CheckForUpdatesAsync();
    }

    /// <summary>
    /// Saves the connection settings. Pointing them at another database forgets the known version.
    /// </summary>
    public async Task<bool> SaveOptionsAsync(SettingsSyncOptions options)
    {
        await _gate.WaitAsync();

        try
        {
            var updated = options.Copy();

            updated.InstanceId = _options.InstanceId;
            updated.LastKnownVersionId = updated.HasSameTarget(_options) ? _options.LastKnownVersionId : 0;
            updated.CheckIntervalMinutes = Math.Clamp(updated.CheckIntervalMinutes, MinCheckIntervalMinutes, MaxCheckIntervalMinutes);

            await _optionsStore.SaveAsync(updated);

            _options = updated;

            _store?.Dispose();

            _store = null;

            ApplySchedule();

            StatusText = Localizer.Text(IsActive ? "Sync_Saved" : "Sync_Disabled");

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _logError?.Invoke("Saving settings database connection", exception);

            StatusText = Localizer.Format("Sync_SaveFailed", exception.Message);

            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Connects, creates missing tables and verifies the encryption password. Returns the newest stored version.
    /// </summary>
    public async Task<(bool Connected, SettingsVersionInfo? Latest)> ConnectAsync()
    {
        SettingsVersionInfo? latest = null;

        var connected = await RunAsync(async store =>
        {
            await store.InitializeAsync();

            latest = await store.GetLatestAsync();
            StatusText = Localizer.Text("Sync_Connected");
        });

        return (connected, latest);
    }

    /// <summary>
    /// Sends the current configuration as a new version.
    /// </summary>
    public Task<bool> UploadAsync()
    {
        return RunAsync(UploadCoreAsync);
    }

    /// <summary>
    /// Sends changes still waiting for the automatic upload, e.g. when the application closes or goes to the background.
    /// </summary>
    public async Task FlushAsync()
    {
        if (_uploadPending && IsActive)
        {
            await RunAsync(UploadCoreAsync);
        }
    }

    /// <summary>
    /// Applies the newest version when it was sent from another installation and is not known here yet.
    /// </summary>
    public Task<bool> CheckForUpdatesAsync()
    {
        return RunAsync(async store =>
        {
            if (_uploadPending)
            {
                // Local changes that have not been sent yet are newer than anything in the database.
                await UploadCoreAsync(store);

                return;
            }

            var latest = await store.GetLatestAsync();

            if (latest is null)
            {
                if (_options.AutoUpload)
                {
                    await UploadCoreAsync(store);
                }
                else
                {
                    StatusText = Localizer.Text("Sync_EmptyDatabase");
                }

                return;
            }

            if (latest.Id <= _options.LastKnownVersionId || latest.InstanceId == _options.InstanceId)
            {
                await RememberVersionAsync(Math.Max(latest.Id, _options.LastKnownVersionId));

                StatusText = Localizer.Format("Sync_UpToDate", DateTime.Now.ToString("t", Localizer.Instance.Culture));

                return;
            }

            await ApplyCoreAsync(store, latest, latest.Id);

            Notified?.Invoke(this, StatusText);
        });
    }

    public Task<IReadOnlyList<SettingsVersionInfo>?> ListVersionsAsync()
    {
        return QueryAsync<IReadOnlyList<SettingsVersionInfo>>(async store => await store.ListAsync());
    }

    /// <summary>
    /// Reads the number of versions kept in the database; null when the database cannot be reached.
    /// </summary>
    public Task<int?> GetRetainedVersionsAsync()
    {
        return QueryAsync<int?>(async store => await store.GetRetainedVersionsAsync());
    }

    /// <summary>
    /// Stores the number of versions kept in the database for every installation and deletes older versions.
    /// </summary>
    public Task<bool> SaveRetainedVersionsAsync(int retainedVersions)
    {
        var count = SettingsVersionRetention.Clamp(retainedVersions);

        return RunAsync(async store =>
        {
            await store.SetRetainedVersionsAsync(count);

            StatusText = Localizer.Format("Sync_RetainedVersionsSaved", count);

            VersionsChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>
    /// Replaces the configuration with the given version. With automatic sending an archived version
    /// is sent again as the newest one, so other installations receive it too.
    /// </summary>
    public Task<bool> ApplyVersionAsync(SettingsVersionInfo version)
    {
        return RunAsync(async store =>
        {
            var latest = await store.GetLatestAsync();
            var latestId = Math.Max(latest?.Id ?? version.Id, version.Id);

            await ApplyCoreAsync(store, version, latestId);

            if (version.Id != latestId && _options.AutoUpload)
            {
                var applied = StatusText;

                await UploadCoreAsync(store);

                StatusText = applied + " " + StatusText;
            }
        });
    }

    /// <summary>
    /// Treats the version as present here, so automatic checking does not apply it.
    /// </summary>
    public async Task MarkKnownAsync(long versionId)
    {
        await _gate.WaitAsync();

        try
        {
            await RememberVersionAsync(versionId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            ReportError(exception, exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        _configuration.Saved -= OnConfigurationSaved;

        _checkTimer.Tick -= OnCheckTimerTick;

        _checkTimer.Dispose();

        _uploadTimer.Tick -= OnUploadTimerTick;

        _uploadTimer.Dispose();

        _store?.Dispose();

        _store = null;
    }

    private static string Describe(SettingsSyncException exception)
    {
        return exception.Failure switch
        {
            SettingsSyncFailure.ConnectionFailed => Localizer.Format("Sync_Error_ConnectionFailed", exception.Message),
            SettingsSyncFailure.WrongEncryptionPassword => Localizer.Text("Sync_Error_WrongEncryptionPassword"),
            SettingsSyncFailure.CorruptedData => Localizer.Text("Sync_Error_CorruptedData"),
            SettingsSyncFailure.UnsupportedSchema => Localizer.Text("Sync_Error_UnsupportedSchema"),
            SettingsSyncFailure.VersionNotFound => Localizer.Text("Sync_Error_VersionNotFound"),
            _ => exception.Message
        };
    }

    private async Task UploadCoreAsync(IRemoteSettingsStore store)
    {
        _uploadTimer.Stop();

        var changeCount = _localChangeCount;
        var result = await store.UploadAsync(_configuration.Current.CreateSnapshot(), _options.InstanceId);

        if (changeCount == _localChangeCount)
        {
            _uploadPending = false;
        }

        await RememberVersionAsync(result.Version.Id);

        StatusText = result.Created
            ? Localizer.Format("Sync_Uploaded", result.Version.Id)
            : Localizer.Format("Sync_UploadUnchanged", result.Version.Id);

        VersionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ApplyCoreAsync(IRemoteSettingsStore store, SettingsVersionInfo version, long knownVersionId)
    {
        var configuration = await store.DownloadAsync(version.Id);

        _uploadTimer.Stop();

        _uploadPending = false;

        await _configuration.ReplaceAsync(configuration);
        await RememberVersionAsync(knownVersionId);

        StatusText = Localizer.Format("Sync_Applied", version.Id, version.MachineName,
            version.CreatedAt.ToLocalTime().ToString("g", Localizer.Instance.Culture));

        VersionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RememberVersionAsync(long versionId)
    {
        if (versionId == _options.LastKnownVersionId)
        {
            return;
        }

        _options.LastKnownVersionId = versionId;

        await _optionsStore.SaveAsync(_options.Copy());
    }

    private Task<bool> RunAsync(Func<IRemoteSettingsStore, Task> operation)
    {
        return RunCoreAsync(async store =>
        {
            await operation(store);

            return true;
        }, false);
    }

    private Task<T?> QueryAsync<T>(Func<IRemoteSettingsStore, Task<T?>> operation)
    {
        return RunCoreAsync(operation, default);
    }

    /// <summary>
    /// Runs one database operation at a time and reports failures in the status text.
    /// </summary>
    private async Task<T> RunCoreAsync<T>(Func<IRemoteSettingsStore, Task<T>> operation, T failed)
    {
        if (!IsActive)
        {
            StatusText = Localizer.Text("Sync_Disabled");

            return failed;
        }

        await _gate.WaitAsync();

        IsBusy = true;

        try
        {
            if (_isDisposed)
            {
                return failed;
            }

            _store ??= _storeFactory.Create(_options);

            return await operation(_store);
        }
        catch (SettingsSyncException exception)
        {
            ReportError(exception, Describe(exception));

            return failed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Saving the applied configuration or the known version on this installation failed.
            ReportError(exception, exception.Message);

            return failed;
        }
        finally
        {
            IsBusy = false;

            _gate.Release();
        }
    }

    private void ReportError(Exception exception, string message)
    {
        _logError?.Invoke("Settings database synchronization", exception);

        StatusText = Localizer.Format("Sync_Failed", message);

        Notified?.Invoke(this, StatusText);
    }

    private void ApplySchedule()
    {
        _checkTimer.Stop();

        if (IsActive && _options.AutoCheck)
        {
            _checkTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(_options.CheckIntervalMinutes, MinCheckIntervalMinutes, MaxCheckIntervalMinutes));

            _checkTimer.Start();
        }

        if (!IsActive || !_options.AutoUpload)
        {
            _uploadTimer.Stop();

            _uploadPending = false;
        }
    }

    private void OnConfigurationSaved(object? sender, EventArgs e)
    {
        if (_isDisposed || !IsActive || !_options.AutoUpload)
        {
            return;
        }

        // Settings pages save on every edit; send once the user pauses.
        _localChangeCount++;
        _uploadPending = true;

        _uploadTimer.Stop();
        _uploadTimer.Start();
    }

    private async void OnUploadTimerTick(object? sender, EventArgs e)
    {
        _uploadTimer.Stop();

        try
        {
            if (_uploadPending)
            {
                await RunAsync(UploadCoreAsync);
            }
        }
        catch (Exception exception)
        {
            ReportError(exception, exception.Message);
        }
    }

    private async void OnCheckTimerTick(object? sender, EventArgs e)
    {
        try
        {
            await CheckForUpdatesAsync();
        }
        catch (Exception exception)
        {
            ReportError(exception, exception.Message);
        }
    }
}
