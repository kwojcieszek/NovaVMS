namespace NovaVMS.Core.Models;

/// <summary>
/// Settings of this computer only. Stored apart from the configuration and never sent to the settings
/// database or included in an export.
/// </summary>
public sealed class LocalSettings
{
    public bool UseOptionalProtocol { get; set; }

    /// <summary>
    /// Opens the main window in full screen when the application starts.
    /// </summary>
    public bool StartFullScreen { get; set; }

    /// <summary>
    /// Cameras in one row of the mobile live preview; 0 chooses the count giving the largest pictures.
    /// </summary>
    public int PreviewColumns { get; set; }

    /// <summary>
    /// Keeps the mobile interface in portrait whatever way the phone is held; a full screen camera still
    /// turns to landscape. On by default, also for settings files saved before the option existed.
    /// </summary>
    public bool LockRotation { get; set; } = true;

    /// <summary>
    /// User logged in without a password when the application starts; empty shows the login window.
    /// </summary>
    public string AutoLoginUserName { get; set; } = string.Empty;

    /// <summary>
    /// Size of the interface text in percent of the default size. 100 by default, also for settings files
    /// saved before the option existed.
    /// </summary>
    public int FontScalePercent { get; set; } = 100;

    /// <summary>
    /// Saved view marked as active: opened when the application starts and the target of cameras added from
    /// the resource tree. Empty opens the first view.
    /// </summary>
    public Guid? ActiveViewId { get; set; }

    public LocalSettings Copy()
    {
        return (LocalSettings)MemberwiseClone();
    }
}
