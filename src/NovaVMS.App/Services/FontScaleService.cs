using Avalonia;
using Avalonia.Controls;

namespace NovaVMS.App.Services;

/// <summary>
/// Scales the text of the whole application by the local text size setting. The text sizes are
/// application resources, so overriding them updates every open window at once.
/// </summary>
public sealed class FontScaleService
{
    public const int MinimumPercent = 50;
    public const int MaximumPercent = 200;
    public const int DefaultPercent = 100;

    // Fluent theme sizes are scaled together with the application ones, so controls keep their proportions.
    private static readonly string[] FontSizeKeys =
    [
        "ControlContentThemeFontSize",
        "ToolTipContentThemeFontSize",
        "TabItemHeaderFontSize",
        "CalendarFontSize",
        "CalendarDayButtonFontSize",
        "NovaFontSizeCaption",
        "NovaFontSizeSmall",
        "NovaFontSizeTitle",
        "NovaFontSizeSubheading",
        "NovaFontSizeHeading",
        "NovaFontSizeDisplay"
    ];

    private readonly Dictionary<string, double> _baseSizes = [];

    public FontScaleService(LocalSettingsService localSettings)
    {
        CaptureBaseSizes();

        Apply(localSettings.Current.FontScalePercent);
    }

    public static int Clamp(int percent)
    {
        return Math.Clamp(percent, MinimumPercent, MaximumPercent);
    }

    public void Apply(int percent)
    {
        var application = Application.Current;

        if (application is null)
        {
            return;
        }

        var scale = Clamp(percent) / 100.0;

        foreach (var (key, size) in _baseSizes)
        {
            application.Resources[key] = Math.Round(size * scale, 1);
        }
    }

    private void CaptureBaseSizes()
    {
        var application = Application.Current;

        if (application is null)
        {
            return;
        }

        foreach (var key in FontSizeKeys)
        {
            if (application.TryGetResource(key, application.ActualThemeVariant, out var value) && value is double size)
            {
                _baseSizes[key] = size;
            }
        }
    }
}
