using NovaVMS.Core.Models;

namespace NovaVMS.Core.Abstractions;

/// <summary>
/// Encrypted settings versions shared through a database.
/// </summary>
public interface IRemoteSettingsStore : IDisposable
{
    /// <summary>
    /// Creates missing tables and verifies the encryption password.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<SettingsVersionInfo?> GetLatestAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stored versions, newest first.
    /// </summary>
    Task<IReadOnlyList<SettingsVersionInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the configuration as a new version unless it equals the newest one, then deletes versions
    /// beyond the number kept in the database.
    /// </summary>
    Task<SettingsUploadResult> UploadAsync(AppConfiguration configuration, Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Number of most recent versions kept in the database.
    /// </summary>
    Task<int> GetRetainedVersionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the number of versions kept in the database and deletes versions beyond it.
    /// </summary>
    Task SetRetainedVersionsAsync(int retainedVersions, CancellationToken cancellationToken = default);

    Task<AppConfiguration> DownloadAsync(long versionId, CancellationToken cancellationToken = default);
}
