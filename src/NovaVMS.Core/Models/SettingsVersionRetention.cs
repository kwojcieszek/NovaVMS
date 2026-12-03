namespace NovaVMS.Core.Models;

/// <summary>
/// Number of most recent settings versions kept in the shared database. The value is stored in the database,
/// so every installation using it deletes older versions in the same way.
/// </summary>
public static class SettingsVersionRetention
{
    public const int Default = 100;
    public const int Minimum = 1;
    public const int Maximum = 1000;

    public static int Clamp(int count)
    {
        return Math.Clamp(count, Minimum, Maximum);
    }
}
