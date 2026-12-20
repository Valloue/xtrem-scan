using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Serilog;
using Xtrem.Logging;
using XtremScan.Models;
using XtremScan.Services;
using XtremScan.ViewModels;

namespace XtremScan;

/// <summary>
/// Point d'entrée : journal (module Xtrem.Logging) AVANT tout le reste, DI, fenêtre principale,
/// accroche de fin de session Windows, puis vérification de mise à jour en fond (D-UPDATE).
/// Fermeture qualifiée par <see cref="AppLifetime"/> (raison écrite au journal, réglages sauvés).
/// </summary>
/// <remarks>
/// Grosse mise à jour : journal branché ici au lot D3 ; réglages (<see cref="ISettingsService"/>), thème et
/// <c>MainWindow</c> injectée au lot D5 ; mise à jour automatique et <see cref="AppLifetime"/> (référence Commun) au lot D6 ;
/// télémétrie (options <c>Telemetry</c>, <c>IsEnabled</c>, <c>Refresh</c>) au lot D7.
/// </remarks>
public partial class App : Application
{
    // Chronomètre de démarrage : lancé au chargement du type App, donc avant le constructeur.
    private static readonly Stopwatch _startup = Stopwatch.StartNew();

    private readonly LoggingHost _host;
    private readonly ServiceProvider _services;
    private readonly ILogger<App> _logger;
    private readonly ISettingsService _settings;
    private readonly AppLifetime _lifetime;
    private readonly CancellationTokenSource _appCancellation = new();
    private MainWindow? _window;
    private string? _appliedTheme;
    private HostShutdownHook? _shutdownHook;
    private volatile bool _windowsSessionEnding;

    /// <summary>Conteneur de services (les pages y prennent leur ViewModel).</summary>
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>Fenêtre principale (sélecteur de dossier, dialogues).</summary>
    public static Window MainWindow { get; private set; } = null!;

    public App()
    {
        // 0. DllImport de l'app (wintrust, dwmapi, cfgmgr32) : toujours depuis System32, jamais le dossier de l'exe.
        NativeLibraryPolicy.Install(typeof(App).Assembly);

        // 1. Journal en premier : un échec plus loin est déjà tracé.
        // Télémétrie (D-TELEMETRIE) : jeton posé au build par Xtrem.Logging.targets (null sans .env → inactive).
        _host = XtremLog.Initialize(new XtremLogOptions
        {
            AppName = "XtremScan",
            EventPrefix = LogEvents.Prefix,
            Telemetry = new XtremTelemetryOptions { Token = Xtrem.Logging.Generated.XtremLogsToken.Value },
        });
        CrashHandlers.Install(_host);
        _host.Session.Open();
        UnhandledException += OnUnhandledException;

        // 2. Anciennes données (%LOCALAPPDATA%\XtremScan) copiées une fois vers %LOCALAPPDATA%\Xtrem\XtremScan,
        //    avant la lecture des réglages et du brouillon (grosse mise à jour, lot D4). Échec → bandeau discret dans
        //    MainWindow (réponse de l'utilisateur du 2026-11-02), nouvel essai au lancement suivant.
        var notices = new StartupNotices(LegacyDataFailed: !LegacyDataMigration.Run(_host.Logger));

        // 3. Services.
        _services = ConfigureServices(_host, notices);
        Services = _services;
        _logger = _services.GetRequiredService<ILogger<App>>();
        _settings = _services.GetRequiredService<ISettingsService>();
        _lifetime = _services.GetRequiredService<AppLifetime>();
        // Journal détaillé (DEBUG) toujours actif (module 1.3.0) ; l'envoi suit ce seul réglage.
        // Relu dans le fichier avant chaque envoi (une autre instance a pu le changer) ; inconnu sous verrou : ni envoi, ni
        // suppression. Rien ne part avant ce branchement.
        _host.Telemetry.IsEnabled = _settings.ReadTelemetryChoice;
        // Thème et télémétrie suivis à chaque changement de réglage.
        _settings.Changed += OnSettingsChanged;

        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // Bandeau de mise à jour : créé ici, sur le thread UI (il en garde le DispatcherQueue).
            var banner = _services.GetRequiredService<UpdateBannerViewModel>();
            var window = new MainWindow(
                banner,
                _services.GetRequiredService<ILogger<MainWindow>>(),
                _services.GetRequiredService<StartupNotices>());
            MainWindow = window;
            _window = window;
            ApplyTheme(_settings.Current.Theme);
            window.Closed += OnMainWindowClosed;
            window.Activate();

            AttachShutdownHook(WinRT.Interop.WindowNative.GetWindowHandle(window));
            // Arrêts exécutés en ordre inverse d'inscription : mise à jour annulée, brouillon écrit, accroche retirée ;
            // puis AppLifetime sauve les réglages et ferme le journal.
            _lifetime.RegisterStop("accroche fin de session", () => _shutdownHook?.Dispose());
            // Dernier état du brouillon (geste du curseur Zoom encore en attente, etc.) écrit avant de fermer le journal.
            // DraftFlush ne crée aucun ViewModel : sans page Scanner ouverte, rien n'est inscrit, rien n'est écrit.
            _lifetime.RegisterStop("brouillon", () => _services.GetService<DraftFlush>()?.Run());
            _lifetime.RegisterStop("mise à jour", () => _appCancellation.Cancel());

            // Durée à la milliseconde depuis la construction de App (Process.StartTime n'a qu'une précision à la seconde).
            var startupMs = _startup.ElapsedMilliseconds;
            _logger.LogEvt(LogLevel.Information, LogEvents.AppStart, LogCategories.App, "ok",
                "Fenêtre principale affichée en {DurationMs} ms", startupMs);

            // Mise à jour (D-UPDATE) : après l'affichage, en fond, jamais bloquante (échec réseau = un WARN).
            var token = _appCancellation.Token;
            _ = Task.Run(() => banner.PrepareAsync(token), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Fenêtre principale impossible : FATAL (CRASH-UI) puis arrêt qualifié « erreur ».
            CrashHandlers.HandleUiException(_host, ex, appContinues: false);
            _lifetime.Shutdown("erreur", 1);
        }
    }

    private static ServiceProvider ConfigureServices(LoggingHost host, StartupNotices notices)
    {
        var services = new ServiceCollection();

        // ILogger<T> → Serilog du module. Filtrage par host.LevelSwitch uniquement (d'où Trace ici).
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddSerilog(host.Logger, dispose: false);
        });
        services.AddSingleton(host);
        services.AddSingleton(host.Build);
        services.AddSingleton(notices);

        services.AddSingleton<ISettingsService, SettingsService>();
        // Activité critique propre à l'app (Q13) : acquisition, enregistrement du PDF, reconnaissance du texte.
        services.AddSingleton<ScanCriticalActivity>();
        services.AddSingleton<ICriticalActivity>(sp => sp.GetRequiredService<ScanCriticalActivity>());
        services.AddSingleton<AppLifetime>();
        services.AddSingleton<IAppLifetime>(sp => sp.GetRequiredService<AppLifetime>());
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<WiaScannerService>();
        services.AddSingleton<BrotherScanClient>();
        services.AddSingleton<ScannerAddressResolver>();
        services.AddSingleton<ScannerMemory>();
        services.AddSingleton<IScannerService, ScannerService>();
        // Brouillon d'un geste encore en attente écrit à la fermeture : ScanViewModel s'inscrit dans DraftFlush.
        // Enregistré par son type (pas de fabrique) : ValidateOnBuild contrôle ses dépendances.
        services.AddSingleton<DraftFlush>();
        services.AddSingleton<UpdateBannerViewModel>();
        services.AddSingleton<ScanViewModel>();
        services.AddSingleton<AboutViewModel>();
        services.AddTransient<SettingsViewModel>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private void AttachShutdownHook(IntPtr hwnd)
    {
        // WM_ENDSESSION n'arrive que sur une fenêtre de niveau supérieur : la fenêtre principale.
        _shutdownHook = HostShutdownHook.TryAttach(hwnd, () =>
        {
            _windowsSessionEnding = true;
            _host.Session.NoteWindowsSessionEnding();
            // Windows termine le process peu après WM_ENDSESSION, sans attendre la fermeture de la fenêtre :
            // arrêt propre tout de suite, réglages sauvés et LIFE-002 écrits en premier (AppLifetime, raison « windows »),
            // puis les arrêts inscrits (brouillon compris). Sans cela : LIFE-005 puis plus rien, et LIFE-003 WARN
            // « fin-session-windows » au lancement suivant (modèle de Commun, Xtrem Video Downloader, 2026-11-25).
            // Fenêtre fermée ensuite par Windows : Stop ne refait rien.
            _logger.LogEvt(LogLevel.Information, LogEvents.AppClose, LogCategories.App, "windows",
                "Fin de session Windows : arrêt de l'app");
            _lifetime.Stop("windows");
        }, () =>
        {
            // Fermeture demandée par un installeur (Restart Manager, ENDSESSION_CLOSEAPP) : en pratique la mise à jour
            // lancée par l'app, après l'UAC. Arrêt qualifié « mise-a-jour » (brouillon et réglages sauvés, journal fermé),
            // pas une fin de session Windows.
            _logger.LogEvt(LogLevel.Information, LogEvents.AppClose, LogCategories.App, "mise-a-jour",
                "Fermeture demandée par l'installeur de mise à jour");
            _lifetime.Shutdown("mise-a-jour");
        });
        if (_shutdownHook is null)
        {
            NativeCalls.LogFailure(
                _host.Logger.Evt(LogEvents.ShutdownHook, LogCategories.App, "degrade"),
                "SetWindowSubclass",
                setsLastError: true);
        }
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_lifetime.IsStopping)
            return; // arrêt déjà fait (fin de session Windows, mise à jour) : journal fermé, rien à refaire

        var reason = _windowsSessionEnding ? "windows" : "utilisateur";
        _logger.LogEvt(LogLevel.Information, LogEvents.AppClose, LogCategories.App, reason,
            "Fermeture de la fenêtre principale ({ShutdownReason})", reason);

        // Brouillon écrit, réglages sauvés (revue n° 19, R-1 : un changement fait sous verrou est écrit ici), services
        // arrêtés, journal fermé (LIFE-002 avec la raison) ; le process se termine ensuite tout seul.
        _lifetime.Stop(reason);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var theme = _settings.Current.Theme;
        // Réglage télémétrie coupé : file vidée tout de suite, pas à la prochaine passe.
        _host.Telemetry.Refresh();
        if (_window is not null)
            _window.DispatcherQueue.TryEnqueue(() => ApplyTheme(theme));
    }

    private void ApplyTheme(string theme)
    {
        if (_window is null || string.Equals(_appliedTheme, theme, StringComparison.Ordinal))
            return;

        _services.GetRequiredService<IThemeService>().Apply(_window, theme);
        _appliedTheme = theme;
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // Exception UI interceptée : ERROR (Handled=true), l'app continue.
        CrashHandlers.HandleUiException(_host, e.Exception, appContinues: true);
        e.Handled = true;
    }
}
