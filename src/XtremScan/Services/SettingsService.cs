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

    private readonly object _gate = new();
    private readonly ILogger<SettingsService> _logger;
    private readonly string _path;

    /// <summary>Changements de la session pas encore écrits, rejoués dans l'ordre sur les valeurs relues avant chaque écriture.</summary>
    private readonly List<Action<AppSettings>> _pendingChanges = [];

    /// <summary>Fichier présent mais jamais lu depuis le lancement (verrou) : <see cref="Current"/> ne vient pas de lui.</summary>
    private bool _fileNotRead;

    private bool _heldWriteLogged;

    public SettingsService(ILogger<SettingsService> logger)
        : this(logger, AppPaths.SettingsFile)
    {
    }

    /// <summary>Constructeur de test : fichier de réglages injecté.</summary>
    internal SettingsService(ILogger<SettingsService> logger, string path)
    {
        _logger = logger;
        _path = path;
        Current = LoadAtStartup(out var repaired);
        if (repaired)
            Write();
    }

    public AppSettings Current { get; private set; }

    public event EventHandler? Changed;

    public void Update(Action<AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            change(Current);
            Current.Theme = AppSettings.NormalizeTheme(Current.Theme);
            _pendingChanges.Add(change);
            Write();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Save()
    {
        lock (_gate)
            Write();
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
            "Réglages impossibles à ouvrir ({ExType}) après {Attempts} essais : valeurs par défaut pour cette session, télémétrie coupée, fichier laissé intact et relu avant toute écriture",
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
        var kept = TryKeepInvalidFile();
        repaired = true;
        if (keepSessionValues)
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "invalide",
                "Réglages illisibles à la relecture ({ExType}) : valeurs de la session gardées et réécrites, ancien fichier conservé={Kept}",
                exType, kept);
        }
        else
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "invalide",
                "Réglages illisibles ({ExType}) : valeurs par défaut, télémétrie coupée, ancien fichier conservé={Kept}",
                exType, kept);
        }

        return settings;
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
                    "Réglages non écrits ({ExType}) : le fichier n'a pas pu être relu, il n'est pas écrasé ; la modification reste en mémoire, nouvel essai à la suivante",
                    failure);
            }
            else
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
        else if (outcome == ReadOutcome.Absent)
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
        if (!TryRereadBeforeWrite())
            return;

        var temp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(Current, Json));
            File.Move(temp, _path, overwrite: true);
            // Écrits : plus rien à rejouer (une valeur changée ensuite dans le fichier vient d'une autre instance).
            _pendingChanges.Clear();
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsSave, LogCategories.Settings, "ok", "Réglages écrits");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Changements gardés : rejoués à l'écriture suivante, ou à la fermeture (Save).
            TryDelete(temp);
            _logger.LogEvt(LogLevel.Warning, ex, LogEvents.SettingsSave, LogCategories.Settings, "echec",
                "Écriture des réglages impossible : la modification reste en mémoire, nouvel essai à la suivante");
        }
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
