using System.Runtime.InteropServices;
using XtremScan.Models;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Windows.UI.ViewManagement;
using Xtrem.Logging;

namespace XtremScan.Services;

/// <summary>Thème de l'interface (Système / Clair / Sombre).</summary>
public interface IThemeService
{
    /// <summary>Applique <paramref name="theme"/> (<c>system</c> | <c>light</c> | <c>dark</c>) au contenu et à la barre de titre.</summary>
    void Apply(Window window, string theme);
}

/// <summary>
/// <c>RequestedTheme</c> sur la racine de la fenêtre (les pages et dialogues suivent), et barre de titre Win32
/// claire ou sombre via <c>DWMWA_USE_IMMERSIVE_DARK_MODE</c>. À appeler sur le thread UI.
/// </summary>
public sealed class ThemeService : IThemeService
{
    private const int DwmUseImmersiveDarkMode = 20;

    private readonly ILogger<ThemeService> _logger;
    private int _titleBarWarned;

    public ThemeService(ILogger<ThemeService> logger) => _logger = logger;

    public void Apply(Window window, string theme)
    {
        ArgumentNullException.ThrowIfNull(window);
        var normalized = AppSettings.NormalizeTheme(theme);
        if (window.Content is FrameworkElement root)
        {
            root.RequestedTheme = normalized switch
            {
                AppSettings.ThemeLight => ElementTheme.Light,
                AppSettings.ThemeDark => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        }

        var dark = normalized == AppSettings.ThemeDark || (normalized == AppSettings.ThemeSystem && IsSystemDark());
        ApplyTitleBar(window, dark);
        _logger.LogEvt(LogLevel.Information, LogEvents.ThemeApplied, LogCategories.Ui, "ok",
            "Thème appliqué : {Theme} (barre de titre {TitleBar})", normalized, dark ? "sombre" : "claire");
    }

    /// <summary>Thème Windows des applications : fond sombre = mode sombre.</summary>
    private static bool IsSystemDark()
    {
        try
        {
            var background = new UISettings().GetColorValue(UIColorType.Background);
            return background.R + background.G + background.B < 3 * 128;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private void ApplyTitleBar(Window window, bool dark)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero)
            return;

        var value = dark ? 1 : 0;
        var hr = DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref value, sizeof(int));
        if (hr != 0 && Interlocked.Exchange(ref _titleBarWarned, 1) == 0)
        {
            // Une ligne par session : sur une version de Windows sans cet attribut, l'échec se répéterait à chaque changement.
            _logger.LogEvt(LogLevel.Warning, LogEvents.ThemeApplied, LogCategories.Ui, "degrade",
                "Échec de l'API {Api} : HRESULT {HResultHex}, barre de titre laissée au thème Windows",
                "DwmSetWindowAttribute", "0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
