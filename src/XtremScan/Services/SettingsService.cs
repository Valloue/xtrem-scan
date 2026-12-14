using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using XtremScan.Models;
using Microsoft.Extensions.Logging;
using Xtrem.Logging;

namespace XtremScan.Services;

/// <summary>
/// <c>settings.json</c> dans <see cref="AppPaths.SettingsFile"/>. Écriture atomique : <c>.tmp</c> puis remplacement.
/// Aucune exception ne remonte à l'appelant : un échec d'écriture est journalisé (WARN) et l'app continue.
/// <para>
/// Lecture tolérante, clé par clé : une clé au mauvais type prend sa valeur par défaut, les autres sont gardées ;
/// un fichier qui n'est pas du JSON prend les valeurs par défaut. Dans les deux cas une copie est mise de côté
/// (<c>settings.json.invalide</c>) et les réglages réparés sont écrits tout de suite.
/// </para>
/// <para>
/// Le fichier n'est <b>jamais écrasé sans avoir été relu</b> : chaque écriture (<see cref="Update"/>, <see cref="Save"/>)
/// le relit d'abord, reprend ses valeurs, puis rejoue par-dessus les seuls changements de cette session pas encore écrits.
/// Une clé que cette session n'a pas changée n'est donc jamais remise à une valeur périmée : avec deux instances de
/// l'app, la télémétrie coupée dans l'une n'est pas remise à <c>true</c> par l'autre. Même clé changée des deux côtés :
/// la dernière écriture gagne.
/// </para>
/// <para>
/// Fichier présent mais impossible à ouvrir (verrou d'un antivirus ou d'une sauvegarde, droits) : au lancement, quelques
/// essais puis valeurs par défaut en mémoire ; à l'écriture, rien n'est écrit tant qu'il ne se relit pas (les changements
/// restent en mémoire, rejoués à l'écriture suivante ou à la fermeture par <see cref="Save"/>).
/// </para>
/// <para>
/// <see cref="AppSettings.TelemetryEnabled"/> n'est jamais remis à <c>true</c> faute de lecture (rule telemetrie.md) :
/// fichier pas encore relu, fichier qui n'est pas du JSON, ou clé <c>telemetryEnabled</c> au mauvais type → <c>false</c>.
/// Seules l'absence du fichier ou l'absence de la clé (fichier d'une version sans télémétrie) donnent le défaut <c>true</c>.
/// </para>
/// <para>
/// Une <b>coupure de la télémétrie survit à un fichier qu'on ne peut pas écrire</b> (rule telemetrie.md) : attribut lecture
/// seule retiré ; toute écriture remise est réessayée seule toutes les quelques secondes ; tant que la coupure n'est pas dans
/// <c>settings.json</c>, un fichier témoin voisin (<c>settings.json.telemetrie-coupee</c>) la garde : les autres instances le
/// lisent avant chaque envoi, le lancement suivant et toute écriture l'appliquent. Un choix « activé » de cette session
/// essaie de le retirer ; s'il ne se retire pas, ce choix reste en attente, sa suppression est réessayée seule, rien ne part
/// et l'utilisateur est prévenu (<see cref="TelemetryChoiceNotSaved"/>). Rien d'écrivable : même avertissement, et cette
/// fenêtre n'envoie plus rien (une autre fenêtre qui lit encore le fichier, elle, continue : limites de la rule).
/// </para>
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Propriétés de <see cref="AppSettings"/> par nom JSON (insensible à la casse, comme le sérialiseur).</summary>
    private static readonly Dictionary<string, PropertyInfo> Keys = BuildKeyMap();

    /// <summary>Essais de lecture au lancement quand le fichier ne s'ouvre pas, et attente entre deux essais.</summary>
    private const int LoadAttempts = 3;
    private static readonly TimeSpan LoadRetryDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Relecture avant l'écriture d'un fichier déjà lu : un verrou bref (une autre instance remplace le fichier) est
    /// réessayé. Attente courte : l'appel vient souvent du thread UI.
    /// </summary>
    private const int RereadAttempts = 3;
    private static readonly TimeSpan RereadRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Écriture remise (verrou, droits) : nouvel essai seul, sans attendre un autre réglage ni la fermeture.</summary>
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(5);

    private static readonly Action<AppSettings> TurnTelemetryOff = s => s.TelemetryEnabled = false;

    /// <summary>Réactivation déjà écrite que seul le témoin retient encore (<see cref="_witnessStuck"/>).</summary>
    private static readonly Action<AppSettings> TurnTelemetryOn = s => s.TelemetryEnabled = true;

    private readonly object _gate = new();
    private readonly ILogger<SettingsService> _logger;
    private readonly string _path;

    /// <summary>Présent : une coupure de la télémétrie reste à écrire dans <see cref="_path"/>, quelle que soit l'instance qui la fera.</summary>
    private readonly string _witnessPath;
    private readonly TimeSpan _retryDelay;
    private Timer? _retryTimer;

    /// <summary>Essai automatique en cours : pas de ligne par essai (une au début de la période, une à la réussite).</summary>
    private bool _retrying;

    /// <summary>Changements de la session pas encore écrits, rejoués dans l'ordre sur les valeurs relues avant chaque écriture.</summary>
    private readonly List<Action<AppSettings>> _pendingChanges = [];

    /// <summary>Fichier présent mais jamais lu depuis le lancement (verrou) : <see cref="Current"/> ne vient pas de lui.</summary>
    private bool _fileNotRead;

    private bool _heldWriteLogged;

    /// <summary>La dernière suppression du témoin a été refusée (handle tenu, droits).</summary>
    private bool _witnessStuck;

    /// <summary>Fichier abîmé déjà signalé et copié : ni nouveau WARN ni nouvelle copie tant qu'il n'est pas remplacé.</summary>
    private bool _invalidFileReported;

    public SettingsService(ILogger<SettingsService> logger)
        : this(logger, AppPaths.SettingsFile)
    {
    }

    /// <summary>Constructeur de test : fichier de réglages injecté.</summary>
    internal SettingsService(ILogger<SettingsService> logger, string path, TimeSpan? retryDelay = null)
    {
        _logger = logger;
        _path = path;
        _witnessPath = path + ".telemetrie-coupee";
        _retryDelay = retryDelay ?? DefaultRetryDelay;
        Current = LoadAtStartup(out var repaired);
        var witness = File.Exists(_witnessPath);
        if (witness)
        {
            Current.TelemetryEnabled = false;
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "temoin",
                "Coupure de la télémétrie pas encore écrite dans les réglages, retrouvée à son témoin : elle s'applique");
        }

        if (repaired || witness)
            Write();
    }

    public AppSettings Current { get; private set; }

    public bool TelemetryChoiceNotSaved { get; private set; }

    public event EventHandler? Changed;

    public void Update(Action<AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            change(Current);
            Current.Theme = AppSettings.NormalizeTheme(Current.Theme);
            _pendingChanges.Add(change);
            // Télémétrie réactivée : ce choix est plus récent que toute coupure en attente.
            if (TelemetryChoiceOf([change]) == true)
                TryDeleteWitness();
            Write();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Save()
    {
        lock (_gate)
            Write();
    }

    public bool? ReadTelemetryChoice()
    {
        bool? choice;
        bool changed;
        lock (_gate)
        {
            var before = Current.TelemetryEnabled;
            choice = ReadTelemetryChoiceHoldingGate();
            changed = Current.TelemetryEnabled != before;
        }

        // Hors verrou, comme Update : la page Réglages réaffiche la valeur en vigueur (tests n° 13, N-2).
        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
        return choice;
    }

    private bool? ReadTelemetryChoiceHoldingGate()
    {
        // Un choix de cette session pas encore écrit (écriture suspendue par un verrou) passe avant le fichier.
        // Il décide s'il fixe la valeur quelle qu'en soit la valeur de départ ; un autre réglage en attente ne compte pas.
        var pending = TelemetryChoiceOf(_pendingChanges);

        // Réactivation que le témoin retient : il vaut encore coupure pour les autres instances et le lancement suivant.
        // Rien ne part, mais la file est gardée (un témoin bloqué n'est pas un retrait du consentement).
        if (pending == true && _witnessStuck && File.Exists(_witnessPath))
            return null;

        if (pending is not null)
            return pending;

        // Coupure d'une autre instance pas encore écrite : elle vaut, et cette instance essaiera de l'écrire si l'autre a disparu.
        if (File.Exists(_witnessPath))
        {
            Current.TelemetryEnabled = false;
            ArmRetry();
            return false;
        }

        string text;
        try
        {
            if (!File.Exists(_path))
                return _fileNotRead ? null : Current.TelemetryEnabled;

            text = File.ReadAllText(_path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return _fileNotRead ? null : Current.TelemetryEnabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null; // verrou ou droits : le fichier existe, son contenu est inconnu
        }

        var choice = ParseTelemetryChoice(text);
        if (choice != Current.TelemetryEnabled)
        {
            Current.TelemetryEnabled = choice;
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "relu",
                "Télémétrie relue dans le fichier : {TelemetryEnabled} (autre instance, ou fichier de nouveau lisible)", choice);
        }

        return choice;
    }

    /// <summary>Valeur de télémétrie que ces changements fixent quelle que soit la valeur de départ ; <c>null</c> s'ils n'y touchent pas.</summary>
    private static bool? TelemetryChoiceOf(IEnumerable<Action<AppSettings>> changes)
    {
        var fromOff = new AppSettings { TelemetryEnabled = false };
        var fromOn = new AppSettings { TelemetryEnabled = true };
        foreach (var change in changes)
        {
            change(fromOff);
            change(fromOn);
        }

        return fromOff.TelemetryEnabled == fromOn.TelemetryEnabled ? fromOn.TelemetryEnabled : null;
    }

    /// <summary>Mêmes règles que la lecture complète : pas du JSON ou clé au mauvais type → <c>false</c> ; clé absente → <c>true</c>.</summary>
    private static bool ParseTelemetryChoice(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var choice = true;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (Keys.TryGetValue(property.Name, out var target) && target.Name == nameof(AppSettings.TelemetryEnabled))
                    choice = property.Value.ValueKind == JsonValueKind.True;
            }

            return choice;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private enum ReadOutcome
    {
        Absent,
        Read,
        Locked
    }

    private AppSettings LoadAtStartup(out bool repaired)
    {
        string? failure = null;
        for (var attempt = 1; attempt <= LoadAttempts; attempt++)
        {
            var outcome = TryRead(out var settings, out repaired, out failure, keepSessionValues: false);
            if (outcome != ReadOutcome.Locked)
                return settings;

            if (attempt < LoadAttempts)
                Thread.Sleep(LoadRetryDelay);
        }

        // Fichier présent mais pas lu : valeurs par défaut pour la session, sans télémétrie, et fichier intact.
        _fileNotRead = true;
        repaired = false;
        _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "verrouille",
            "Réglages impossibles à ouvrir ({ErrorType}) après {Attempts} essais : valeurs par défaut pour cette session, envoi de télémétrie suspendu tant que le fichier ne se relit pas, fichier laissé intact et relu avant toute écriture",
            failure, LoadAttempts);
        return new AppSettings { TelemetryEnabled = false };
    }

    /// <summary>
    /// Une lecture du fichier. <paramref name="repaired"/> : le fichier était invalide (en tout ou en partie), une copie
    /// a été mise de côté et les réglages réparés sont à écrire. <paramref name="keepSessionValues"/> : relecture avant
    /// l'écriture d'un fichier déjà lu ; un fichier abîmé y laisse en place les valeurs de la session (seul le texte du
    /// journal change), et les lignes DEBUG de lecture ne sont pas répétées à chaque écriture.
    /// </summary>
    private ReadOutcome TryRead(out AppSettings settings, out bool repaired, out string? failure, bool keepSessionValues)
    {
        repaired = false;
        failure = null;
        string text;
        try
        {
            if (!File.Exists(_path))
            {
                LogAbsent(keepSessionValues);
                settings = new AppSettings();
                return ReadOutcome.Absent;
            }

            text = File.ReadAllText(_path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Fichier retiré entre le test et la lecture : comme absent.
            LogAbsent(keepSessionValues);
            settings = new AppSettings();
            return ReadOutcome.Absent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Verrou ou droits : le fichier existe, son contenu est inconnu. Ce n'est pas un fichier invalide.
            failure = ex.GetType().Name;
            settings = new AppSettings { TelemetryEnabled = false };
            return ReadOutcome.Locked;
        }

        settings = Parse(text, keepSessionValues, out repaired);
        if (!repaired)
            _invalidFileReported = false;

        if (!repaired && !keepSessionValues)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "ok",
                "Réglages chargés (thème {Theme}, télémétrie {TelemetryEnabled})", settings.Theme, settings.TelemetryEnabled);
        }

        return ReadOutcome.Read;
    }

    private void LogAbsent(bool keepSessionValues)
    {
        if (!keepSessionValues)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "defaut",
                "Réglages absents : valeurs par défaut");
        }
    }

    /// <summary>Lecture clé par clé : une clé au mauvais type ne fait pas perdre les autres.</summary>
    private AppSettings Parse(string text, bool keepSessionValues, out bool repaired)
    {
        var settings = new AppSettings();

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            return Invalid(settings, ex.GetType().Name, keepSessionValues, out repaired);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Invalid(settings, "JsonValueKind." + document.RootElement.ValueKind, keepSessionValues, out repaired);

            var invalidKeys = new List<string>();
            var telemetryInvalid = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!Keys.TryGetValue(property.Name, out var target))
                    continue; // clé inconnue : ignorée

                try
                {
                    target.SetValue(settings, property.Value.Deserialize(target.PropertyType, Json));
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
                {
                    invalidKeys.Add(target.Name);
                    if (target.Name == nameof(AppSettings.TelemetryEnabled))
                        telemetryInvalid = true;
                }
            }

            settings.Theme = AppSettings.NormalizeTheme(settings.Theme);
            repaired = invalidKeys.Count > 0;
            if (!repaired)
                return settings;

            if (telemetryInvalid)
                settings.TelemetryEnabled = false;

            if (AlreadyReportedInvalid())
                return settings;

            var kept = TryKeepInvalidFile();
            // Noms des clés seulement (noms de propriétés du code), jamais leurs valeurs.
            if (keepSessionValues)
            {
                _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "cle-invalide",
                    "Réglages relus avant écriture : {Count} clé(s) au mauvais type ({Keys}), valeurs de la session gardées et réécrites, ancien fichier conservé={Kept}",
                    invalidKeys.Count, string.Join(",", invalidKeys), kept);
            }
            else
            {
                _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "cle-invalide",
                    "Réglages : {Count} clé(s) au mauvais type remise(s) par défaut ({Keys}), autres valeurs gardées, télémétrie {TelemetryEnabled}, ancien fichier conservé={Kept}",
                    invalidKeys.Count, string.Join(",", invalidKeys), settings.TelemetryEnabled, kept);
            }

            return settings;
        }
    }

    private AppSettings Invalid(AppSettings settings, string exType, bool keepSessionValues, out bool repaired)
    {
        // Contenu illisible : télémétrie coupée (jamais remise à true faute de lecture), copie mise de côté.
        settings.TelemetryEnabled = false;
        repaired = true;
        if (AlreadyReportedInvalid())
            return settings;

        var kept = TryKeepInvalidFile();
        if (keepSessionValues)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "invalide",
                "Réglages illisibles à la relecture ({ErrorType}) : valeurs de la session gardées et réécrites, ancien fichier conservé={Kept}",
                exType, kept);
        }
        else
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "invalide",
                "Réglages illisibles ({ErrorType}) : valeurs par défaut, télémétrie coupée, ancien fichier conservé={Kept}",
                exType, kept);
        }

        return settings;
    }

    /// <summary>
    /// Fichier abîmé qu'on ne peut pas remplacer : une ligne WARN et une copie au début (même découvert par un essai
    /// automatique, sinon il serait remplacé sans copie), puis DEBUG sur une écriture demandée et rien sur un essai automatique.
    /// </summary>
    private bool AlreadyReportedInvalid()
    {
        if (!_invalidFileReported)
        {
            _invalidFileReported = true;
            return false;
        }

        if (!_retrying)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "invalide-deja",
                "Réglages toujours abîmés : déjà signalés, copie déjà mise de côté");
        }

        return true;
    }

    /// <summary>
    /// Relecture avant chaque écriture. Relu → ses valeurs reprises dans <see cref="Current"/> (même objet), changements
    /// de la session pas encore écrits rejoués par-dessus : une clé que la session n'a pas changée prend la valeur du
    /// fichier (une autre instance a pu l'écrire). Absent → valeurs en mémoire écrites (jamais les défauts d'un fichier
    /// absent : la télémétrie ne repasserait pas à true sans action). Abîmé alors qu'il avait déjà été lu → valeurs de la
    /// session gardées et réécrites. Toujours impossible à ouvrir → pas d'écriture (fichier intact).
    /// </summary>
    private bool TryRereadBeforeWrite()
    {
        var keepSessionValues = !_fileNotRead;
        var attempts = _fileNotRead ? 1 : RereadAttempts;
        ReadOutcome outcome;
        AppSettings fromFile;
        bool repaired;
        string? failure;
        for (var attempt = 1; ; attempt++)
        {
            outcome = TryRead(out fromFile, out repaired, out failure, keepSessionValues);
            if (outcome != ReadOutcome.Locked || attempt >= attempts)
                break;

            Thread.Sleep(RereadRetryDelay);
        }

        if (outcome == ReadOutcome.Locked)
        {
            if (!_heldWriteLogged)
            {
                _heldWriteLogged = true;
                _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsSave, LogCategories.Settings, "suspendu",
                    "Réglages non écrits ({ErrorType}) : le fichier n'a pas pu être relu, il n'est pas écrasé ; la modification reste en mémoire, nouveaux essais seuls",
                    failure);
            }
            else if (!_retrying)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsSave, LogCategories.Settings, "suspendu",
                    "Réglages toujours pas relus : écriture remise");
            }

            return false;
        }

        if (outcome == ReadOutcome.Read && (!repaired || _fileNotRead))
        {
            foreach (var change in _pendingChanges)
                change(fromFile);
            fromFile.Theme = AppSettings.NormalizeTheme(fromFile.Theme);

            // Clés dont la valeur relue (après rejeu) diffère de la mémoire : écrites par une autre instance, ou fichier
            // lu pour la première fois. Noms des propriétés du code seulement, jamais les valeurs.
            var taken = Keys.Values.Distinct()
                .Where(p => !Equals(p.GetValue(fromFile), p.GetValue(Current)))
                .Select(p => p.Name)
                .ToList();
            CopyValues(fromFile, Current);
            if (_fileNotRead || taken.Count > 0)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "relu",
                    "Réglages relus avant écriture ({Outcome}) : {Count} changement(s) de la session rejoué(s), {Taken} clé(s) reprise(s) du fichier ({Keys})",
                    "lu", _pendingChanges.Count, taken.Count, string.Join(",", taken));
            }
        }
        else if (outcome == ReadOutcome.Absent && !_retrying)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "relu",
                "Réglages relus avant écriture ({Outcome}) : valeurs de la session écrites, {Count} changement(s) en attente",
                "absent", _pendingChanges.Count);
        }

        _fileNotRead = false;
        return true;
    }

    private void Write()
    {
        // Coupure en attente à son témoin (autre instance, session d'avant) : écrite avec le reste, sauf choix plus récent de cette session.
        var fromWitness = TelemetryChoiceOf(_pendingChanges) is null && File.Exists(_witnessPath);
        if (fromWitness)
        {
            TurnTelemetryOff(Current);
            _pendingChanges.Add(TurnTelemetryOff);
        }
        else if (_witnessStuck && TelemetryChoiceOf(_pendingChanges) == true)
        {
            TryDeleteWitness();
        }

        if (!TryRereadBeforeWrite())
        {
            WriteHeld(fromWitness);
            return;
        }

        var temp = _path + ".tmp";
        try
        {
            var telemetryChoice = TelemetryChoiceOf(_pendingChanges);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(Current, Json));
            ClearReadOnly();
            File.Move(temp, _path, overwrite: true);
            // Écrits : plus rien à rejouer (une valeur changée ensuite dans le fichier vient d'une autre instance).
            _pendingChanges.Clear();
            _heldWriteLogged = false;
            _invalidFileReported = false;
            var witnessRemains = telemetryChoice is not null && !TryDeleteWitness();

            // Réactivation écrite, mais le témoin vaudrait encore coupure à la passe suivante : le choix reste en attente.
            var activationHeld = witnessRemains && telemetryChoice == true;
            TelemetryChoiceNotSaved = activationHeld;
            if (activationHeld)
            {
                _pendingChanges.Add(TurnTelemetryOn);
                ArmRetry();
            }

            if (!_retrying || !witnessRemains)
                _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsSave, LogCategories.Settings, "ok", "Réglages écrits");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Changements gardés : rejoués à l'essai suivant, à l'écriture suivante ou à la fermeture (Save).
            TryDelete(temp);
            if (!_retrying)
            {
                _logger.LogEvt(LogLevel.Warning, ex, LogEvents.SettingsSave, LogCategories.Settings, "echec",
                    "Écriture des réglages impossible : la modification reste en mémoire, nouveaux essais seuls");
            }

            WriteHeld(fromWitness);
        }
    }

    /// <summary>
    /// Écriture remise. Une coupure de la télémétrie ne reste pas seulement en mémoire : témoin écrit (elle survit à la
    /// fermeture, et les autres instances la voient) ; sinon l'utilisateur est prévenu, comme pour une réactivation que le
    /// témoin retient. Nouvel essai armé dans tous les cas.
    /// </summary>
    private void WriteHeld(bool fromWitness)
    {
        if (fromWitness)
            _pendingChanges.Remove(TurnTelemetryOff); // le témoin la garde : pas de changement propre à cette session

        TelemetryChoiceNotSaved = TelemetryChoiceOf(_pendingChanges) switch
        {
            false => !TryWriteWitness(),
            true => _witnessStuck && File.Exists(_witnessPath),
            null => false
        };
        ArmRetry();
    }

    private bool TryWriteWitness()
    {
        if (File.Exists(_witnessPath))
            return true;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_witnessPath)!);
            File.WriteAllText(_witnessPath, "Coupure de la télémétrie à écrire dans settings.json.");
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsSave, LogCategories.Settings, "temoin",
                "Coupure de la télémétrie gardée dans son témoin, en attendant de pouvoir écrire les réglages");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!TelemetryChoiceNotSaved)
            {
                _logger.LogEvt(LogLevel.Warning, ex, LogEvents.SettingsSave, LogCategories.Settings, "temoin-echec",
                    "Coupure de la télémétrie écrite nulle part : cette fenêtre n'envoie plus rien, utilisateur prévenu dans Réglages");
            }

            return false;
        }
    }

    /// <summary>
    /// Retire le témoin, attribut lecture seule compris (sauvegarde restaurée). Refus : il reste en place et vaut coupure,
    /// jamais l'inverse ; une réactivation reste alors en attente (<see cref="Write"/>). Une ligne au début du refus.
    /// </summary>
    private bool TryDeleteWitness()
    {
        try
        {
            if (File.Exists(_witnessPath))
            {
                var attributes = File.GetAttributes(_witnessPath);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(_witnessPath, attributes & ~FileAttributes.ReadOnly);
                File.Delete(_witnessPath);
            }

            _witnessStuck = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_witnessStuck)
            {
                _logger.LogEvt(LogLevel.Warning, ex, LogEvents.SettingsSave, LogCategories.Settings, "temoin-echec",
                    "Témoin de coupure de la télémétrie non retiré : rien ne part depuis cette fenêtre tant qu'une réactivation attend, nouveaux essais seuls");
            }

            _witnessStuck = true;
            return false;
        }
    }

    private void ArmRetry()
    {
        _retryTimer ??= new Timer(_ => RetryWrite(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _retryTimer.Change(_retryDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Nouvel essai seul : un verrou levé ne doit pas attendre un autre réglage ni la fermeture (tests n° 13, D-2).</summary>
    private void RetryWrite()
    {
        try
        {
            bool changed;
            lock (_gate)
            {
                // Dossier retiré entre-temps : rien à faire ici, la prochaine écriture ou la fermeture le recréera.
                if ((_pendingChanges.Count == 0 && !File.Exists(_witnessPath)) || !Directory.Exists(Path.GetDirectoryName(_path)))
                    return;

                // Réactivation déjà écrite, seul le témoin la retient : pas de réécriture du fichier à chaque essai.
                if (_pendingChanges is [var only] && only == TurnTelemetryOn && !TryDeleteWitness())
                {
                    ArmRetry();
                    return;
                }

                var before = (JsonSerializer.Serialize(Current, Json), TelemetryChoiceNotSaved);
                _retrying = true;
                try
                {
                    Write();
                }
                finally
                {
                    _retrying = false;
                }

                changed = before != (JsonSerializer.Serialize(Current, Json), TelemetryChoiceNotSaved);
            }

            if (changed)
                Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // Fil du minuteur : rien ne doit en sortir.
            _logger.LogEvt(LogLevel.Warning, ex, LogEvents.SettingsSave, LogCategories.Settings, "echec",
                "Nouvel essai d'écriture des réglages interrompu");
        }
    }

    /// <summary>
    /// Attribut lecture seule (sauvegarde restaurée, fichier copié) : retiré, le fichier appartient à l'app et le choix de
    /// l'utilisateur doit pouvoir s'y écrire. Un refus ici suit le chemin d'une écriture impossible.
    /// </summary>
    private void ClearReadOnly()
    {
        if (!File.Exists(_path))
            return;

        var attributes = File.GetAttributes(_path);
        if ((attributes & FileAttributes.ReadOnly) == 0)
            return;

        File.SetAttributes(_path, attributes & ~FileAttributes.ReadOnly);
        _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsSave, LogCategories.Settings, "lecture-seule",
            "Attribut lecture seule retiré des réglages pour y écrire");
    }

    /// <summary>Copie mise de côté ; l'original reste en place jusqu'à l'écriture des réglages réparés.</summary>
    private bool TryKeepInvalidFile()
    {
        try
        {
            File.Copy(_path, _path + ".invalide", overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Valeurs copiées dans l'objet existant : qui garde une référence à <see cref="Current"/> voit les valeurs relues.</summary>
    private static void CopyValues(AppSettings from, AppSettings to)
    {
        foreach (var property in Keys.Values.Distinct())
            property.SetValue(to, property.GetValue(from));
    }

    private static Dictionary<string, PropertyInfo> BuildKeyMap()
    {
        var map = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.SetMethod is not { IsPublic: true } || property.GetIndexParameters().Length > 0)
                continue;
            if (property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
                continue;

            var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                ?? Json.PropertyNamingPolicy!.ConvertName(property.Name);
            map[name] = property;
        }

        return map;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fichier temporaire orphelin : remplacé à la prochaine écriture.
        }
    }
}
