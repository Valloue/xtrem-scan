using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using XtremScan.Models;
using Microsoft.Extensions.Logging;
using Xtrem.Logging;

namespace XtremScan.Services;

/// <summary>Mise à jour automatique (D-UPDATE, rule auto-update.md).</summary>
public interface IUpdateService
{
    /// <summary>GET du manifeste. Null si à jour, manifeste refusé ou réseau absent (jamais d'exception, sauf annulation).</summary>
    Task<UpdateCheckResult?> CheckForUpdateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Télécharge le Setup vers le cache (<c>.part</c> puis renommage). Null si le téléchargement échoue (réseau, HTTP,
    /// disque). Cache valide réutilisé. Le SHA-256 du fichier reçu n'est PAS contrôlé ici : appeler ensuite
    /// <see cref="VerifyHashAsync"/> (obligatoire), qui supprime un fichier non conforme — l'appelant distingue ainsi
    /// « téléchargement échoué » de « fichier non conforme ».
    /// </summary>
    Task<string?> DownloadAsync(UpdateCheckResult update, IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Recalcule le SHA-256 du fichier. Différent de l'attendu → fichier supprimé, false.</summary>
    Task<bool> VerifyHashAsync(string path, string expectedSha256, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-hash + Authenticode sur le fichier tenu ouvert, puis lancement de l'installation Inno silencieuse : l'UAC est
    /// demandée par l'installeur lui-même, qui ferme ensuite l'app (arrêt « mise-a-jour »). <see cref="UpdateInstallResult.Started"/>
    /// = installeur lancé, l'app attend ; s'il s'arrête sans installer, <see cref="InstallerEnded"/> est levé.
    /// </summary>
    Task<UpdateInstallResult> InstallAndRestartAsync(UpdateCheckResult update, CancellationToken cancellationToken = default);

    /// <summary>Installeur arrêté sans rien installer (UAC refusée, échec) pendant que l'app tourne. Levé sur un fil de fond.</summary>
    event EventHandler<UpdateInstallResult>? InstallerEnded;
}

/// <summary>
/// Check / téléchargement silencieux / SHA-256 / installeur Inno.
/// HTTPS uniquement, hôte en liste autorisée, redirections suivies seulement vers la même liste,
/// <c>sha256</c> obligatoire, jamais de blocage de l'app (un échec réseau = un WARN, réessai au prochain démarrage).
/// Aucun type WinUI ici : le ViewModel gère le thread UI.
/// </summary>
public sealed partial class UpdateService : IUpdateService, IDisposable
{
    public const string ManifestUrl = "https://xtrem.valloue.fr/xtremscan/downloads/versions.json";
    public const string DownloadRoot = "https://xtrem.valloue.fr/xtremscan/";

    /// <summary>Seul hôte autorisé pour le manifeste, les redirections et les Setups.</summary>
    public const string AllowedHost = "xtrem.valloue.fr";

    /// <summary>Arguments Inno : installation silencieuse, l'installeur ferme l'app et la relance (<c>skipifnotsilent</c>).</summary>
    public const string InstallerArguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";

    /// <summary>
    /// Empreinte SHA-256 du certificat de signature de la suite Xtrem (« CN=Xtrem, O=valloue.fr », auto-signé, valable
    /// jusqu'au 2036-10-28, D-SIGN). Un Setup n'est installé que s'il porte une signature intacte de CE certificat :
    /// non signé, signé par un autre certificat ou modifié → refusé. Auto-signé, il n'est pas reconnu par Windows :
    /// c'est cette empreinte, pas la chaîne de confiance, qui authentifie le Setup. Le SHA-256 du manifeste ne suffit
    /// pas seul : il vient du même serveur que le Setup.
    /// </summary>
    public const string PinnedCertificateSha256Default = "B45C1D3C693D7F39E2ABF099912F7DEB13DE374DE4ACFFCD24D762492E55FA1C";

    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
    private const int MaxRedirects = 3;
    private const int Win32ErrorCancelled = 1223;
    // Code de sortie d'Inno Setup : installation annulée avant de commencer (en /VERYSILENT : UAC refusée).
    private const int InnoExitCancelledBeforeInstall = 2;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly ISettingsService _settings;
    private readonly ICriticalActivity _activity;
    private readonly IAppLifetime _lifetime;
    private readonly ILogger<UpdateService> _logger;
    private readonly HttpClient _http;
    private readonly string _updatesDirectory;
    private readonly string _localVersion;

    public UpdateService(ISettingsService settings, ICriticalActivity activity, IAppLifetime lifetime, ILogger<UpdateService> logger)
        : this(settings, activity, lifetime, logger, CreateHandler(), AppPaths.Updates, ReadLocalVersion())
    {
    }

    /// <summary>Constructeur de TEST : handler HTTP, dossier de cache et version locale injectés.</summary>
    internal UpdateService(
        ISettingsService settings,
        ICriticalActivity activity,
        IAppLifetime lifetime,
        ILogger<UpdateService> logger,
        HttpMessageHandler handler,
        string updatesDirectory,
        string localVersion)
    {
        _settings = settings;
        _activity = activity;
        _lifetime = lifetime;
        _logger = logger;
        _updatesDirectory = updatesDirectory;
        _localVersion = localVersion;

        // Délais gérés par appel (15 s pour le manifeste, 60 s sans données pendant un téléchargement).
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(AppPaths.AppName, localVersion));
        _http.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
        _http.DefaultRequestHeaders.Pragma.Add(new NameValueHeaderValue("no-cache"));
    }

    /// <summary>Empreinte SHA-256 exigée du certificat signataire du Setup (voir <see cref="PinnedCertificateSha256Default"/>).</summary>
    public string PinnedCertificateSha256 { get; init; } = PinnedCertificateSha256Default;

    /// <summary>Version locale comparée au manifeste (<c>major.minor.patch</c>).</summary>
    public string LocalVersion => _localVersion;

    public async Task<UpdateCheckResult?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateCheck, LogCategories.Update, "debut",
            "Vérification des mises à jour (version locale {LocalVersion})", _localVersion);

        VersionInfo? manifest;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CheckTimeout);
            using var response = await SendAsync(new Uri(ManifestUrl), HttpCompletionOption.ResponseContentRead, LogEvents.UpdateCheck, timeout.Token)
                .ConfigureAwait(false);
            if (response is null)
                return null; // redirection refusée, déjà journalisée

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Update, "http-erreur",
                    "Manifeste de mise à jour indisponible : HTTP {StatusCode} sur {ManifestUrl}, nouvel essai au prochain démarrage",
                    (int)response.StatusCode, ManifestUrl);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            manifest = await JsonSerializer.DeserializeAsync<VersionInfo>(stream, Json, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Update, "timeout",
                "Manifeste de mise à jour sans réponse en {TimeoutS} s ({ManifestUrl}), nouvel essai au prochain démarrage",
                (int)CheckTimeout.TotalSeconds, ManifestUrl);
            return null;
        }
        catch (HttpRequestException ex)
        {
            // Réseau absent ou serveur injoignable : attendu, une ligne sans pile d'appels.
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Update, "reseau",
                "Manifeste de mise à jour injoignable ({ErrorType} : {Reason}) sur {ManifestUrl}, nouvel essai au prochain démarrage",
                ex.GetType().Name, ex.HttpRequestError.ToString(), ManifestUrl);
            return null;
        }
        catch (JsonException ex)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Update, "manifeste-invalide",
                "Manifeste de mise à jour illisible (ligne {JsonLine}), aucune mise à jour", ex.LineNumber);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogEvt(LogLevel.Warning, ex, LogEvents.UpdateCheck, LogCategories.Update, "echec",
                "Vérification des mises à jour impossible, nouvel essai au prochain démarrage");
            return null;
        }

        return Evaluate(manifest, clock);
    }

    public async Task<string?> DownloadAsync(UpdateCheckResult update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var target = update.CachedInstallerPath;
        Directory.CreateDirectory(_updatesDirectory);

        // Cache déjà bon : pas de second téléchargement.
        var cached = await HashMatchesAsync(target, update.Sha256, cancellationToken).ConfigureAwait(false);
        if (cached == true)
        {
            _logger.LogEvt(LogLevel.Information, LogEvents.UpdateCache, LogCategories.Update, "reutilise",
                "Setup {LatestVersion} déjà en cache et valide", update.LatestVersion);
            progress?.Report(1);
            return target;
        }

        if (cached == false)
        {
            DeleteQuietly(target);
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateCache, LogCategories.Update, "obsolete",
                "Setup en cache différent du manifeste : supprimé");
        }

        var part = target + ".part";
        DeleteQuietly(part);
        var clock = Stopwatch.StartNew();
        _logger.LogEvt(LogLevel.Information, LogEvents.UpdateDownload, LogCategories.Update, "debut",
            "Téléchargement de la mise à jour {LatestVersion}", update.LatestVersion);

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            stall.CancelAfter(CheckTimeout);
            using var response = await SendAsync(new Uri(update.DownloadUrl), HttpCompletionOption.ResponseHeadersRead, LogEvents.UpdateDownload, stall.Token)
                .ConfigureAwait(false);
            if (response is null)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateDownload, LogCategories.Update, "http-erreur",
                    "Téléchargement de la mise à jour refusé : HTTP {StatusCode} sur {DownloadUrl}", (int)response.StatusCode, update.DownloadUrl);
                return null;
            }

            var total = response.Content.Headers.ContentLength ?? -1;
            long copied = 0;
            await using (var input = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                var lastQuarter = 0;
                while (true)
                {
                    stall.CancelAfter(StallTimeout); // délai réarmé à chaque bloc : seul un arrêt du flux coupe
                    var read = await input.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    await output.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                    copied += read;
                    if (total > 0)
                    {
                        var ratio = copied / (double)total;
                        progress?.Report(ratio);
                        var quarter = (int)(ratio * 4);
                        if (quarter > lastQuarter && quarter < 4)
                        {
                            lastQuarter = quarter;
                            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateDownload, LogCategories.Update, "progression",
                                "Téléchargement : {Percent} %", quarter * 25);
                        }
                    }
                }

                await output.FlushAsync(stall.Token).ConfigureAwait(false);
            }

            // SHA-256 contrôlé par VerifyHashAsync (étape suivante, obligatoire) : un fichier non conforme y est supprimé
            // et l'appelant l'annonce comme tel, au lieu d'un « téléchargement n'a pas abouti ». Re-hash aussi à l'installation.
            File.Move(part, target, overwrite: true);
            progress?.Report(1);
            _logger.LogEvt(LogLevel.Information, LogEvents.UpdateDownload, LogCategories.Update, "ok",
                "Mise à jour {LatestVersion} téléchargée ({Bytes} octets) en {DurationMs} ms",
                update.LatestVersion, copied, clock.ElapsedMilliseconds);
            return target;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DeleteQuietly(part);
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateDownload, LogCategories.Update, "annule",
                "Téléchargement de la mise à jour annulé (fermeture de l'app)");
            throw;
        }
        catch (OperationCanceledException)
        {
            DeleteQuietly(part);
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateDownload, LogCategories.Update, "timeout",
                "Téléchargement de la mise à jour bloqué plus de {TimeoutS} s : abandonné, nouvel essai au prochain démarrage",
                (int)StallTimeout.TotalSeconds);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(part);
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateDownload, LogCategories.Update, "echec",
                "Téléchargement de la mise à jour interrompu ({ErrorType} : {Reason}), nouvel essai au prochain démarrage",
                ex.GetType().Name,
                // Le message d'une IOException contient souvent le chemin complet (profil utilisateur) : type + HResult seulement.
                ex is HttpRequestException http ? http.HttpRequestError.ToString() : "0x" + ex.HResult.ToString("X8"));
            return null;
        }
    }

    public async Task<bool> VerifyHashAsync(string path, string expectedSha256, CancellationToken cancellationToken = default)
    {
        var expected = NormalizeSha256(expectedSha256);
        if (expected is null)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateVerify, LogCategories.Security, "sha256-invalide",
                "SHA-256 attendu absent ou mal formé : aucune installation");
            return false;
        }

        var matches = await HashMatchesAsync(path, expected, cancellationToken).ConfigureAwait(false);
        switch (matches)
        {
            case true:
                _logger.LogEvt(LogLevel.Information, LogEvents.UpdateVerify, LogCategories.Security, "ok",
                    "SHA-256 du Setup vérifié");
                return true;
            case false:
                DeleteQuietly(path);
                _logger.LogEvt(LogLevel.Error, LogEvents.UpdateVerify, LogCategories.Security, "mismatch",
                    "SHA-256 du Setup différent du manifeste : fichier supprimé, aucune installation");
                return false;
            default:
                _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateVerify, LogCategories.Security, "absent",
                    "Setup introuvable ou illisible pour la vérification SHA-256");
                return false;
        }
    }

    public async Task<UpdateInstallResult> InstallAndRestartAsync(UpdateCheckResult update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        cancellationToken.ThrowIfCancellationRequested();

        if (_activity.IsBusy)
        {
            // Refus voulu, expliqué par le bandeau : Information, jamais Warning (rule logs.md § Lu par le récap).
            _logger.LogEvt(LogLevel.Information, LogEvents.UpdateInstall, LogCategories.Update, "refuse-activite",
                "Installation refusée : activité critique en cours ({BusyReason})", _activity.BusyReason ?? "non précisée");
            return UpdateInstallResult.CriticalActivity;
        }

        var path = update.CachedInstallerPath;

        // Le Setup est tenu ouvert SANS partage d'écriture ni de suppression, du hash jusqu'à la fermeture de l'app :
        // le dossier updates est inscriptible par l'utilisateur, et l'installeur relance sa partie élevée depuis ce même
        // fichier une fois l'UAC acceptée. Tant qu'il est tenu, un autre process ne peut ni le remplacer, ni le renommer,
        // ni renommer son dossier. Il est relâché à la fermeture de l'app par l'installeur, ou quand l'installeur s'arrête.
        var held = OpenHeld(path);
        if (held is null)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateInstall, LogCategories.Update, "setup-absent",
                "Installation refusée : Setup absent du cache");
            return UpdateInstallResult.MissingInstaller;
        }

        Process? installer = null;
        try
        {
            var matches = await HashMatchesAsync(held, update.Sha256, cancellationToken).ConfigureAwait(false);
            if (matches is null)
            {
                _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateInstall, LogCategories.Update, "setup-absent",
                    "Installation refusée : Setup illisible dans le cache");
                return UpdateInstallResult.MissingInstaller;
            }

            if (matches == false)
            {
                held.Dispose(); // fermé d'abord : sinon la suppression est refusée par notre propre partage
                DeleteQuietly(path);
                _logger.LogEvt(LogLevel.Error, LogEvents.UpdateVerify, LogCategories.Security, "mismatch",
                    "Installation refusée : SHA-256 du Setup différent du manifeste, fichier supprimé");
                return UpdateInstallResult.HashInvalid;
            }

            // WinVerifyTrust ouvre le fichier en lecture : compatible avec le partage en lecture seule tenu ici.
            if (!IsSignatureAccepted(path))
                return UpdateInstallResult.SignatureInvalid;

            _settings.Save();

            // Pas de verbe « runas » : l'installeur (PrivilegesRequired=admin) demande lui-même l'UAC et garde un process
            // non élevé, d'où [Run] runasoriginaluser relance l'app avec les droits de l'utilisateur. Lancé déjà élevé,
            // il relancerait l'app élevée (et, avec un autre compte administrateur, sous ce compte).
            var start = new ProcessStartInfo
            {
                FileName = path,
                Arguments = InstallerArguments,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? _updatesDirectory
            };

            // ShellExecute peut attendre une réponse UAC (manifeste de l'installeur) : hors du thread UI.
            installer = await Task.Run(() => Process.Start(start), CancellationToken.None).ConfigureAwait(false);
            if (installer is null)
                throw new InvalidOperationException("Process.Start n'a pas rendu de process pour l'installeur.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Win32ErrorCancelled)
        {
            held.Dispose();
            // Choix de l'utilisateur (UAC refusée), l'app continue : Information (rule logs.md § Lu par le récap).
            _logger.LogEvt(LogLevel.Information, LogEvents.UpdateInstall, LogCategories.Update, "uac-refuse",
                "Installation annulée : autorisation Windows refusée (Win32 {Win32Error}), l'app continue", ex.NativeErrorCode);
            return UpdateInstallResult.UacCancelled;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            held.Dispose();
            _logger.LogEvt(LogLevel.Error, ex, LogEvents.UpdateInstall, LogCategories.Update, "echec",
                "Lancement de l'installeur impossible");
            return UpdateInstallResult.Failed;
        }
        finally
        {
            // Lancé : le fichier reste tenu par WatchInstallerAsync. Sinon (refus, erreur, retour anticipé) : relâché.
            if (installer is null)
                held.Dispose();
        }

        // L'app NE se ferme PAS ici : l'installeur demande l'UAC, puis sa partie élevée ferme l'app (Restart Manager,
        // /CLOSEAPPLICATIONS → arrêt « mise-a-jour » par l'accroche de fin de session). UAC refusée : l'installeur
        // s'arrête sans rien installer, l'app continue (InstallerEnded).
        _logger.LogEvt(LogLevel.Information, LogEvents.UpdateInstall, LogCategories.Update, "lance",
            "Installeur {LatestVersion} lancé en mode silencieux, en attente de l'autorisation Windows", update.LatestVersion);
        _ = WatchInstallerAsync(installer, held, update.LatestVersion);
        return UpdateInstallResult.Started;
    }

    /// <summary>
    /// Attend la fin de l'installeur en gardant le Setup verrouillé. L'app fermée par l'installeur : rien à faire.
    /// Installeur arrêté alors que l'app tourne encore : code ≠ 0 → rien n'est installé (UAC refusée, échec), l'app
    /// continue ; code 0 → installé sans que l'app ait été fermée, elle s'arrête pour laisser la place à la nouvelle version.
    /// </summary>
    private async Task WatchInstallerAsync(Process installer, FileStream held, string latestVersion)
    {
        int exitCode;
        try
        {
            await installer.WaitForExitAsync().ConfigureAwait(false);
            exitCode = installer.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            exitCode = -1;
        }
        finally
        {
            installer.Dispose();
            await held.DisposeAsync().ConfigureAwait(false);
        }

        if (_lifetime.IsStopping)
            return;

        if (exitCode == 0)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateInstall, LogCategories.Update, "installe-sans-fermeture",
                "Mise à jour {LatestVersion} installée sans que l'installeur ait fermé l'app : arrêt", latestVersion);
            _lifetime.Shutdown("mise-a-jour");
            return;
        }

        // Code de sortie = la mesure qui tranche (rule logs.md § Lu par le récap). Code 2 d'Inno Setup : annulé avant le
        // début de l'installation ; en /VERYSILENT il n'y a ni page ni bouton Annuler, c'est le refus de l'UAC par
        // l'utilisateur → choix de l'utilisateur, Information. Tout autre code (échec de l'installeur) → Warning.
        if (exitCode == InnoExitCancelledBeforeInstall)
        {
            _logger.LogEvt(LogLevel.Information, LogEvents.UpdateInstall, LogCategories.Update, "uac-refuse",
                "Installeur arrêté avant d'installer (code {ExitCode} : autorisation Windows refusée), l'app continue", exitCode);
        }
        else
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateInstall, LogCategories.Update, "non-installe",
                "Installeur arrêté sans installer (code {ExitCode} : échec de l'installeur), l'app continue", exitCode);
        }

        InstallerEnded?.Invoke(this, UpdateInstallResult.NotInstalled);
    }

    public event EventHandler<UpdateInstallResult>? InstallerEnded;

    public void Dispose() => _http.Dispose();

    /// <summary>Version de l'assembly (<c>AssemblyInformationalVersion</c>), <c>+build</c> et <c>-prerelease</c> coupés.</summary>
    internal static string ReadLocalVersion()
    {
        var assembly = typeof(UpdateService).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var core = CoreVersion(info);
        if (core is not null)
            return core;

        var version = assembly.GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";
    }

    /// <summary><c>1.2.3-beta+abc</c> → <c>1.2.3</c> ; null si ce n'est pas <c>major.minor.patch</c>.</summary>
    internal static string? CoreVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();
        var cut = text.IndexOfAny(['+', '-']);
        if (cut >= 0)
            text = text[..cut];

        return TryParseSemVer(text, out _) ? text : null;
    }

    /// <summary>Compare <c>major.minor.patch</c> (suffixes coupés). Null si une des deux versions est illisible.</summary>
    internal static int? CompareSemVer(string? left, string? right)
    {
        var a = CoreVersion(left);
        var b = CoreVersion(right);
        if (a is null || b is null || !TryParseSemVer(a, out var x) || !TryParseSemVer(b, out var y))
            return null;

        return x.CompareTo(y);
    }

    /// <summary>64 hex, ramené en minuscules ; null si absent ou mal formé.</summary>
    internal static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim().ToLowerInvariant();
        return Sha256Pattern().IsMatch(text) ? text : null;
    }

    /// <summary>HTTPS, hôte <see cref="AllowedHost"/>, port par défaut, sans identifiants dans l'URL.</summary>
    internal static bool IsAllowedUri(Uri uri) =>
        uri.IsAbsoluteUri
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.IdnHost, AllowedHost, StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>Champ <c>file</c> du manifeste → URL du Setup (relatif résolu contre <see cref="DownloadRoot"/>).</summary>
    internal static Uri? ResolveDownloadUri(string? file) => ResolveDownloadUri(file, out _);

    /// <summary>
    /// Même chose, avec la raison du refus (<paramref name="refusal"/>) : <c>illisible</c> (champ vide ou URL mal formée),
    /// <c>hote</c> (pas HTTPS ou hôte hors liste), <c>chemin</c> (segment <c>..</c> ou <c>.</c>, ou hors du dossier de l'app).
    /// </summary>
    internal static Uri? ResolveDownloadUri(string? file, out string refusal)
    {
        refusal = "illisible";
        if (string.IsNullOrWhiteSpace(file))
            return null;

        var text = file.Trim().Replace('\\', '/');
        Uri? candidate;
        if (text.Contains("://", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text.StartsWith("//", StringComparison.Ordinal) ? "https:" + text : text, UriKind.Absolute, out candidate))
                return null;
        }
        else if (!Uri.TryCreate(new Uri(DownloadRoot), text.TrimStart('/'), out candidate))
        {
            return null;
        }

        refusal = "hote";
        if (!IsAllowedUri(candidate))
            return null;

        // Durcissement : jamais de segment « .. » et le chemin reste sous le dossier de l'app (DownloadRoot).
        refusal = "chemin";
        if (text.Split('/').Any(segment => segment == ".." || segment == "."))
            return null;
        var rootPath = new Uri(DownloadRoot).AbsolutePath;
        var isUnderRoot = candidate.AbsolutePath.StartsWith(rootPath, StringComparison.Ordinal)
            && !candidate.AbsolutePath.Contains("/../", StringComparison.Ordinal);
        if (!isUnderRoot)
            return null;

        refusal = string.Empty;
        return candidate;
    }

    /// <summary>Nom du Setup tiré de l'URL : lettres, chiffres, <c>.</c>, <c>_</c>, <c>-</c>, extension <c>.exe</c>.</summary>
    internal static string? InstallerFileName(Uri uri)
    {
        var name = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? string.Empty);
        return InstallerNamePattern().IsMatch(name) ? name : null;
    }

    private UpdateCheckResult? Evaluate(VersionInfo? manifest, Stopwatch clock)
    {
        if (manifest is null || CoreVersion(manifest.Latest) is not { } latest)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Update, "manifeste-invalide",
                "Manifeste de mise à jour sans version « latest » lisible, aucune mise à jour");
            return null;
        }

        var comparison = CompareSemVer(_localVersion, latest);
        if (comparison is null)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Update, "version-illisible",
                "Version locale {LocalVersion} illisible, aucune mise à jour", _localVersion);
            return null;
        }

        if (comparison >= 0)
        {
            CleanupCache(keepFileName: null);
            _logger.LogEvt(LogLevel.Information, LogEvents.UpdateCheck, LogCategories.Update, "a-jour",
                "Application à jour ({LocalVersion}, dernière {LatestVersion}) en {DurationMs} ms",
                _localVersion, latest, clock.ElapsedMilliseconds);
            return null;
        }

        var release = manifest.Versions?.FirstOrDefault(v => v.Available && CompareSemVer(v.Version, latest) == 0);
        if (release is null)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Update, "version-absente",
                "Version {LatestVersion} annoncée mais absente ou indisponible dans le manifeste", latest);
            return null;
        }

        var sha256 = NormalizeSha256(release.Sha256);
        if (sha256 is null)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Security, "sha256-invalide",
                "Version {LatestVersion} sans SHA-256 valide dans le manifeste : aucun téléchargement", latest);
            return null;
        }

        var uri = ResolveDownloadUri(release.File, out var refusal);
        if (uri is null)
        {
            // Message selon la raison : un « .. » refusé n'est pas un problème d'hôte.
            var why = refusal switch
            {
                "hote" => "HTTPS et hôte " + AllowedHost + " exigés",
                "chemin" => "chemin hors du dossier de l'app ou segment « .. » / « . »",
                _ => "champ « file » vide ou adresse mal formée"
            };
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Security, "url-refusee",
                "URL du Setup {LatestVersion} refusée ({Refusal} : {RefusalDetail})", latest, refusal, why);
            return null;
        }

        var installerName = InstallerFileName(uri);
        if (installerName is null)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.UpdateCheck, LogCategories.Security, "nom-refuse",
                "Nom du Setup {LatestVersion} refusé (attendu : un .exe sans caractère spécial)", latest);
            return null;
        }

        CleanupCache(installerName);
        _logger.LogEvt(LogLevel.Information, LogEvents.UpdateCheck, LogCategories.Update, "disponible",
            "Mise à jour disponible : {LocalVersion} → {LatestVersion} en {DurationMs} ms",
            _localVersion, latest, clock.ElapsedMilliseconds);

        return new UpdateCheckResult
        {
            LocalVersion = _localVersion,
            LatestVersion = latest,
            DownloadUrl = uri.AbsoluteUri,
            Sha256 = sha256,
            CachedInstallerPath = Path.Combine(_updatesDirectory, installerName),
            Notes = release.Notes
        };
    }

    /// <summary>GET avec redirections suivies à la main, chacune contrôlée par <see cref="IsAllowedUri"/>.</summary>
    private async Task<HttpResponseMessage?> SendAsync(Uri uri, HttpCompletionOption completion, string eventCode, CancellationToken cancellationToken)
    {
        var current = uri;
        for (var hop = 0; ; hop++)
        {
            if (!IsAllowedUri(current))
            {
                _logger.LogEvt(LogLevel.Warning, eventCode, LogCategories.Security, "url-refusee",
                    "Adresse de mise à jour refusée ({Scheme}://{Host}) : HTTPS et hôte {AllowedHost} exigés",
                    current.Scheme, current.Host, AllowedHost);
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            if (!IsRedirect(response.StatusCode))
                return response;

            var location = response.Headers.Location;
            var status = (int)response.StatusCode;
            response.Dispose();
            if (location is null || hop >= MaxRedirects)
            {
                _logger.LogEvt(LogLevel.Warning, eventCode, LogCategories.Update, "redirection-refusee",
                    "Redirection HTTP {StatusCode} non suivie (cible absente ou plus de {MaxRedirects} redirections)",
                    status, MaxRedirects);
                return null;
            }

            current = location.IsAbsoluteUri ? location : new Uri(current, location);
            _logger.LogEvt(LogLevel.Debug, eventCode, LogCategories.Update, "redirection",
                "Redirection HTTP {StatusCode} vers {Host}", status, current.Host);
        }
    }

    private static bool IsRedirect(HttpStatusCode code) => code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>
    /// Politique Authenticode (D-SIGN) : signature intacte du certificat épinglé exigée. Valid (certificat reconnu par
    /// Windows) ou Untrusted (auto-signé, inconnu de ce PC) ne passent que si l'empreinte du signataire est celle
    /// épinglée ; non signé, autre certificat, fichier modifié ou vérification impossible → refusé.
    /// </summary>
    private bool IsSignatureAccepted(string path)
    {
        var signature = AuthenticodeVerifier.Verify(path);
        var intact = signature.Status is AuthenticodeStatus.Valid or AuthenticodeStatus.Untrusted;

        if (intact && !string.IsNullOrEmpty(PinnedCertificateSha256)
            && string.Equals(signature.CertificateSha256, PinnedCertificateSha256, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateInstall, LogCategories.Security, "signature-ok",
                "Signature du Setup reconnue : certificat de la suite ({Publisher})", signature.Subject ?? "inconnu");
            return true;
        }

        if (intact)
        {
            _logger.LogEvt(LogLevel.Error, LogEvents.UpdateInstall, LogCategories.Security, "signature-editeur",
                "Installation refusée : Setup signé par un autre certificat ({Publisher}, SHA-256 {CertSha256})",
                signature.Subject ?? "inconnu", signature.CertificateSha256 ?? "inconnu");
            return false;
        }

        _logger.LogEvt(LogLevel.Error, LogEvents.UpdateInstall, LogCategories.Security, "signature-refusee",
            "Installation refusée : {SignatureState} ({HResultHex})", signature.Detail, signature.HResultHex);
        return false;
    }

    /// <summary>true = conforme, false = différent, null = fichier absent ou illisible. Ne journalise rien.</summary>
    private async Task<bool?> HashMatchesAsync(string path, string expectedSha256, CancellationToken cancellationToken)
    {
        var stream = OpenHeld(path);
        if (stream is null)
            return null;

        await using (stream)
            return await HashMatchesAsync(stream, expectedSha256, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Même contrôle sur un fichier déjà ouvert (lu depuis le début) : true / false / null si illisible.</summary>
    private async Task<bool?> HashMatchesAsync(FileStream stream, string expectedSha256, CancellationToken cancellationToken)
    {
        var expected = NormalizeSha256(expectedSha256);
        if (expected is null)
            return null;

        try
        {
            stream.Position = 0;
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateVerify, LogCategories.Update, "illisible",
                "Lecture du Setup impossible pour le SHA-256 ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Ouvre le Setup en lecture, partage en lecture seule (ni écriture ni suppression par un autre process tant qu'il
    /// est ouvert). Null si absent ou illisible.
    /// </summary>
    private FileStream? OpenHeld(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateVerify, LogCategories.Update, "illisible",
                "Ouverture du Setup impossible ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Supprime les anciens Setups de l'app et tous les <c>.part</c> du cache.</summary>
    private void CleanupCache(string? keepFileName)
    {
        try
        {
            if (!Directory.Exists(_updatesDirectory))
                return;

            var removed = 0;
            foreach (var file in Directory.EnumerateFiles(_updatesDirectory, AppPaths.AppName + "-Setup-*.exe"))
            {
                if (!string.Equals(Path.GetFileName(file), keepFileName, StringComparison.OrdinalIgnoreCase) && DeleteQuietly(file))
                    removed++;
            }

            foreach (var file in Directory.EnumerateFiles(_updatesDirectory, "*.part"))
            {
                if (DeleteQuietly(file))
                    removed++;
            }

            if (removed > 0)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateCache, LogCategories.Update, "nettoye",
                    "Cache de mise à jour nettoyé ({Removed} fichier(s))", removed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.UpdateCache, LogCategories.Update, "echec",
                "Nettoyage du cache de mise à jour impossible ({ErrorType})", ex.GetType().Name);
        }
    }

    private static bool DeleteQuietly(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, // chaque redirection est contrôlée par SendAsync
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = CheckTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    private static bool TryParseSemVer(string value, out Version version)
    {
        version = new Version(0, 0, 0);
        var parts = value.Split('.');
        if (parts.Length != 3)
            return false;

        if (!int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        version = new Version(major, minor, patch);
        return true;
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerNamePattern();
}
