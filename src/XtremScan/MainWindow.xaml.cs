using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Xtrem.Logging;
using XtremScan.Pages;
using XtremScan.Services;

namespace XtremScan;

public sealed partial class MainWindow : Window
{
    private readonly ILogger<MainWindow> _logger;

    public MainWindow()
    {
        // Journal du module (grosse mise à jour, lot D3) ; injecté par le constructeur au lot D5/D6 (référence).
        _logger = App.Services.GetRequiredService<ILogger<MainWindow>>();
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "XtremScan.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        // Legacy laisse la barre blanche d'avant Windows 11. UseDefaultAppMode reprend celle du système.
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        }

        AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 760));
        ShowStartupNotices(App.Services.GetRequiredService<StartupNotices>());
    }

    /// <summary>
    /// Copie des anciennes données en échec : bandeau d'avertissement discret (le WARN / ERROR est déjà au journal,
    /// écrit par LegacyDataMigration). Une ligne DEBUG à l'affichage, sans chemin.
    /// </summary>
    private void ShowStartupNotices(StartupNotices notices)
    {
        if (!notices.LegacyDataFailed)
        {
            return;
        }

        LegacyDataBar.Visibility = Visibility.Visible;
        LegacyDataBar.IsOpen = true;
        _logger.LogEvt(LogLevel.Debug, LogEvents.DataMigration, LogCategories.Ui, "bandeau",
            "Bandeau affiché : anciennes données non reprises, nouvel essai au prochain lancement");
    }

    private void LegacyDataBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        LegacyDataBar.Visibility = Visibility.Collapsed;
        // Action de l'utilisateur (croix du bandeau) : une ligne INFO.
        if (args.Reason == InfoBarCloseReason.CloseButton)
        {
            _logger.LogEvt(LogLevel.Information, LogEvents.DataMigration, LogCategories.Usage, "bandeau-ferme",
                "Bandeau des anciennes données fermé par l'utilisateur");
        }
    }

    private void Nav_Loaded(object sender, RoutedEventArgs e)
    {
        Nav.IsPaneOpen = false;
        if (Nav.MenuItems.Count > 0)
        {
            Nav.SelectedItem = Nav.MenuItems[0];
        }
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item)
        {
            return;
        }

        var page = item.Tag switch
        {
            "settings" => typeof(SettingsPage),
            "about" => typeof(AboutPage),
            _ => typeof(ScanPage),
        };

        if (ContentFrame.CurrentSourcePageType == page)
        {
            return;
        }

        var key = item.Tag as string ?? "scan";
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var done = ContentFrame.Navigate(page);
            var elapsedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _logger.LogEvt(LogLevel.Information, LogEvents.Navigate, LogCategories.Usage, done ? "ok" : "echec",
                "Navigation vers {Page}", key);
            // Détail en DEBUG (journal détaillé) : page cible et durée.
            _logger.LogEvt(LogLevel.Debug, LogEvents.Navigate, LogCategories.Usage, done ? "ok" : "echec",
                "Navigation terminée : {PageType} en {DurationMs} ms", page.Name, elapsedMs);
        }
        catch (Exception ex)
        {
            _logger.LogEvt(LogLevel.Error, ex, LogEvents.Navigate, LogCategories.Usage, "echec",
                "Navigation vers {Page} impossible", key);
        }
    }
}
