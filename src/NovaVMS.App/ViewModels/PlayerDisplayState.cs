namespace NovaVMS.App.ViewModels;

/// <summary>
/// Values last sent to one player through the VLC queue. Used only on the UI thread, so
/// repeated progress ticks do not queue identical native calls.
/// </summary>
internal sealed class PlayerDisplayState
{
    private bool _hasAspectRatio;
    private string? _aspectRatio;
    private string? _cropGeometry;

    /// <returns>True when <paramref name="ratio"/> differs from the last value sent.</returns>
    public bool ChangeAspectRatio(string? ratio)
    {
        if (_hasAspectRatio && ratio == _aspectRatio)
        {
            return false;
        }

        _hasAspectRatio = true;
        _aspectRatio = ratio;

        return true;
    }

    /// <returns>True when <paramref name="geometry"/> differs from the last value sent.</returns>
    public bool ChangeCropGeometry(string geometry)
    {
        if (geometry == _cropGeometry)
        {
            return false;
        }

        _cropGeometry = geometry;

        return true;
    }
}
