using XtremScan.Models;
using XtremScan.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Xtrem.Logging;

namespace XtremScan.ViewModels;

/// <summary>
/// Bandeau de mise à jour de la fenêtre principale (D-UPDATE) : « téléchargement… » dès la détection,
/// « prête » + bouton actif quand le SHA-256 est bon. Repousser ferme le bandeau pour la session.
/// Créé sur le thread UI (capture du <see cref="DispatcherQueue"/>) ; <see cref="PrepareAsync"/> tourne en fond.
/// </summary>
public sealed partial class UpdateBannerViewModel : ObservableObject
{
    private readonly IUpdateService _updates;
    private readonly ILogger<UpdateBannerViewModel> _logger;
    private readonly DispatcherQueue _dispatcher;
    private UpdateCheckResult? _pending;
    private int _prepareStarted;
    private int _installing;
    private volatile bool _postponed;

    public UpdateBannerViewModel(IUpdateService updates, ILogger<UpdateBannerViewModel> logger)
    {
        _updates = updates;
        _logger = logger;
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("UpdateBannerViewModel doit être créé sur le thread UI.");
        BannerTitle = "Mise à jour";
        BannerMessage = string.Empty;
        BannerSeverity = InfoBarSeverity.Informational;
        _updates.InstallerEnded += OnInstallerEnded;
    }

    [ObservableProperty]
    public partial bool IsBannerOpen { get; set; }

    [ObservableProperty]
    public partial string BannerTitle { get; set; }

    [ObservableProperty]
    public partial string BannerMessage { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity BannerSeverity { get; set; }

    /// <summary>Setup en cache et SHA-256 vérifié : active « Mettre à jour ».</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial bool IsInstallReady { get; set; }

    /// <summary>Check → bandeau dès la détection → téléchargement → SHA-256 → « prête ». Une seule fois par session.</summary>
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _prepareStarted, 1) == 1)
            return;

        try
        {
            var update = await _updates.CheckForUpdateAsync(cancellationToken).ConfigureAwait(false);
            if (update is null)
                return;

            _pending = update;
            var version = update.LatestVersion;
            Show(InfoBarSeverity.Informational, "Mise à jour disponible",
                "Version " + version + " : téléchargement en cours…", installReady: false);

            var path = await _updates.DownloadAsync(update, progress: null, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(path))
            {
                Show(InfoBarSeverity.Warning, "Mise à jour impossible",
                    "Le téléchargement n'a pas abouti. Nouvel essai au prochain lancement.", installReady: false);
                return;
            }

            if (!await _updates.VerifyHashAsync(path, update.Sha256, cancellationToken).ConfigureAwait(false))
            {
                Show(InfoBarSeverity.Error, "Mise à jour impossible",
                    "Le fichier téléchargé n'est pas conforme et a été supprimé. Nouvel essai au prochain lancement.", installReady: false);
                return;
            }

            Show(InfoBarSeverity.Success, "Mise à jour prête",
                "La version " + version + " est prête. L'installation demandera l'autorisation de Windows puis relancera l'app.",
                installReady: true);
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateVerify, LogCategories.Update, "prete",
                "Bandeau : mise à jour {LatestVersion} prête", version);
        }
        catch (OperationCanceledException)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateCheck, LogCategories.Update, "annule",
                "Préparation de la mise à jour annulée (fermeture de l'app)");
        }
        catch (Exception ex)
        {
            _logger.LogEvt(LogLevel.Warning, ex, LogEvents.UpdateCheck, LogCategories.Update, "echec",
                "Préparation de la mise à jour interrompue, nouvel essai au prochain lancement");
        }
    }

    /// <summary>Repousser : ferme le bandeau pour cette session (il ne se rouvre plus).</summary>
    [RelayCommand]
    private void Postpone()
    {
        _postponed = true;
        IsBannerOpen = false;
        _logger.LogEvt(LogLevel.Information, LogEvents.UpdatePostpone, LogCategories.Usage, "reporte",
            "Mise à jour repoussée par l'utilisateur pour cette session");
    }

    private bool CanApply() => IsInstallReady && _pending is not null;

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        var pending = _pending;
        if (pending is null)
            return;

        // Garde de réentrance : un second clic pendant l'attente de l'UAC ne relance rien.
        if (Interlocked.Exchange(ref _installing, 1) == 1)
            return;

        _logger.LogEvt(LogLevel.Information, LogEvents.UpdateInstall, LogCategories.Usage, "demande",
            "Installation de la mise à jour {LatestVersion} demandée", pending.LatestVersion);

        UpdateInstallResult result;
        try
        {
            result = await _updates.InstallAndRestartAsync(pending).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogEvt(LogLevel.Error, ex, LogEvents.UpdateInstall, LogCategories.Update, "echec",
                "Installation de la mise à jour interrompue");
            result = UpdateInstallResult.Failed;
        }

        // Started : l'installeur tourne, la garde reste posée (aucun second Setup) jusqu'à la fermeture de l'app par
        // l'installeur, ou jusqu'à InstallerEnded. Sinon on libère pour un nouvel essai.
        if (result != UpdateInstallResult.Started)
            Volatile.Write(ref _installing, 0);

        switch (result)
        {
            case UpdateInstallResult.Started:
                SetBanner(InfoBarSeverity.Informational, "Installation de la mise à jour",
                    "Autorisez l'installation dans la fenêtre de Windows. L'app se fermera pendant l'installation, puis se relancera.",
                    installReady: false);
                break;
            case UpdateInstallResult.UacCancelled:
                SetBanner(InfoBarSeverity.Informational, "Mise à jour prête",
                    "Autorisation Windows refusée. Vous pourrez réessayer plus tard.", installReady: true);
                break;
            case UpdateInstallResult.CriticalActivity:
                SetBanner(InfoBarSeverity.Warning, "Mise à jour prête",
                    "Une opération est en cours. Réessayez quand elle sera terminée.", installReady: true);
                break;
            case UpdateInstallResult.SignatureInvalid:
                SetBanner(InfoBarSeverity.Error, "Mise à jour refusée",
                    "La signature du fichier de mise à jour n'est pas valide. Rien n'a été installé.", installReady: false);
                break;
            case UpdateInstallResult.HashInvalid:
            case UpdateInstallResult.MissingInstaller:
                SetBanner(InfoBarSeverity.Error, "Mise à jour impossible",
                    "Le fichier de mise à jour est absent ou n'est pas conforme. Nouvel essai au prochain lancement.", installReady: false);
                break;
            default:
                SetBanner(InfoBarSeverity.Error, "Mise à jour impossible",
                    "L'installation n'a pas pu démarrer. Nouvel essai au prochain lancement.", installReady: false);
                break;
        }
    }

    /// <summary>Installeur arrêté sans installer (UAC refusée, échec) : l'app continue, un nouvel essai est possible.</summary>
    private void OnInstallerEnded(object? sender, UpdateInstallResult result)
    {
        Volatile.Write(ref _installing, 0);
        Show(InfoBarSeverity.Informational, "Mise à jour prête",
            "L'installation n'a pas eu lieu (autorisation Windows refusée ou installation interrompue). Vous pourrez réessayer.",
            installReady: _pending is not null);
    }

    /// <summary>Depuis un thread de fond : met à jour le bandeau sur le thread UI.</summary>
    private void Show(InfoBarSeverity severity, string title, string message, bool installReady) =>
        _dispatcher.TryEnqueue(() => SetBanner(severity, title, message, installReady));

    /// <summary>Thread UI. Après « Repousser », l'état change mais le bandeau reste fermé.</summary>
    private void SetBanner(InfoBarSeverity severity, string title, string message, bool installReady)
    {
        BannerSeverity = severity;
        BannerTitle = title;
        BannerMessage = message;
        IsInstallReady = installReady;
        if (!_postponed)
            IsBannerOpen = true;
    }
}
