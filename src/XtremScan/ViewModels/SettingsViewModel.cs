using System.Diagnostics;
using System.ComponentModel;
using XtremScan.Models;
using XtremScan.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Xtrem.Logging;

namespace XtremScan.ViewModels;

/// <summary>
/// Page Réglages. Chaque changement est écrit tout de suite (<see cref="ISettingsService.Update"/>) ;
/// l'App applique le thème et la télémétrie en écoutant <see cref="ISettingsService.Changed"/>.
/// Après chaque écriture, la page réaffiche les valeurs en vigueur : le service a pu relire un fichier verrouillé
/// au lancement (<see cref="SettingsService"/>), et l'interrupteur de télémétrie doit montrer la vraie valeur.
/// Page ouverte, elle suit aussi les changements venus d'ailleurs (autre instance, fichier de nouveau lisible) :
/// <see cref="StartWatching"/> au chargement de la page, <see cref="StopWatching"/> à son retrait.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    /// <summary>Ordre des boutons radio de la page : Système, Clair, Sombre.</summary>
    private static readonly string[] Themes = [AppSettings.ThemeSystem, AppSettings.ThemeLight, AppSettings.ThemeDark];

    private readonly ISettingsService _settings;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly bool _ready;
    private DispatcherQueue? _queue;
    private bool _syncing;

    public SettingsViewModel(ISettingsService settings, ILogger<SettingsViewModel> logger)
    {
        _settings = settings;
        _logger = logger;
        ThemeIndex = Math.Max(0, Array.IndexOf(Themes, AppSettings.NormalizeTheme(settings.Current.Theme)));
        TelemetryEnabled = settings.Current.TelemetryEnabled;
        TelemetryNotSaved = settings.TelemetryChoiceNotSaved;
        _ready = true; // les valeurs initiales ne sont ni réécrites ni journalisées
    }

    [ObservableProperty]
    public partial int ThemeIndex { get; set; }

    [ObservableProperty]
    public partial bool TelemetryEnabled { get; set; }

    /// <summary>Le choix de télémétrie ne tient pas au-delà de cette fenêtre : la page le dit (rule telemetrie.md).</summary>
    [ObservableProperty]
    public partial bool TelemetryNotSaved { get; set; }

    /// <summary>À appeler sur le fil de la page, à son chargement.</summary>
    public void StartWatching()
    {
        _queue = DispatcherQueue.GetForCurrentThread();
        _settings.Changed -= OnSettingsChanged;
        _settings.Changed += OnSettingsChanged;
        ShowCurrentValues();
    }

    /// <summary>À appeler au retrait de la page : le service vit plus longtemps qu'elle.</summary>
    public void StopWatching() => _settings.Changed -= OnSettingsChanged;

    /// <summary>Peut venir d'un autre fil (relecture du choix par le module, écriture reprise seule).</summary>
    private void OnSettingsChanged(object? sender, EventArgs e) => _queue?.TryEnqueue(ShowCurrentValues);

    partial void OnThemeIndexChanged(int value)
    {
        if (!_ready || _syncing || value < 0 || value >= Themes.Length)
            return;

        var theme = Themes[value];
        _settings.Update(s => s.Theme = theme);
        _logger.LogEvt(LogLevel.Information, LogEvents.SettingChanged, LogCategories.Settings, "ok",
            "Réglage {Setting} modifié : {Value}", "theme", theme);
        ShowCurrentValues();
    }

    partial void OnTelemetryEnabledChanged(bool value)
    {
        if (!_ready || _syncing)
            return;

        _settings.Update(s => s.TelemetryEnabled = value);
        _logger.LogEvt(LogLevel.Information, LogEvents.SettingChanged, LogCategories.Settings, "ok",
            "Réglage {Setting} modifié : {Value}", "telemetrie", value);
        ShowCurrentValues();
    }

    /// <summary>Réaffiche les valeurs en vigueur, sans les réécrire ni les journaliser.</summary>
    private void ShowCurrentValues()
    {
        _syncing = true;
        try
        {
            ThemeIndex = Math.Max(0, Array.IndexOf(Themes, AppSettings.NormalizeTheme(_settings.Current.Theme)));
            TelemetryEnabled = _settings.Current.TelemetryEnabled;
            TelemetryNotSaved = _settings.TelemetryChoiceNotSaved;
        }
        finally
        {
            _syncing = false;
        }
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Logs);
            using var explorer = Process.Start(new ProcessStartInfo { FileName = AppPaths.Logs, UseShellExecute = true });
            _logger.LogEvt(LogLevel.Information, LogEvents.OpenLogsFolder, LogCategories.Usage, "ok",
                "Dossier des journaux ouvert");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogEvt(LogLevel.Warning, ex, LogEvents.OpenLogsFolder, LogCategories.Usage, "echec",
                "Ouverture du dossier des journaux impossible");
        }
    }
}
