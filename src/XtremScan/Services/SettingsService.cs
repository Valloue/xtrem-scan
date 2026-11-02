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
/// Fichier présent mais impossible à ouvrir au lancement (verrou d'un antivirus ou d'une sauvegarde, droits) :
/// quelques essais, puis valeurs par défaut en mémoire. Ce fichier n'est <b>jamais écrasé sans avoir été relu</b> :
/// chaque écriture demandée le relit d'abord ; si la relecture passe, les valeurs du fichier sont reprises et les
/// changements de la session rejoués par-dessus ; sinon rien n'est écrit (les changements restent en mémoire).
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

    private readonly object _gate = new();
    private readonly ILogger<SettingsService> _logger;
    private readonly string _path;

    /// <summary>Changements faits pendant que le fichier n'était pas relu, rejoués sur ses valeurs une fois relu.</summary>
    private readonly List<Action<AppSettings>> _pendingChanges = [];

    /// <summary>Fichier présent mais pas encore relu : il ne doit pas être écrasé.</summary>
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
            if (_fileNotRead)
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
            var outcome = TryRead(out var settings, out repaired, out failure);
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
    /// Une lecture du fichier. <paramref name="repaired"/> : le fichier était invalide (en tout ou en partie),
    /// une copie a été mise de côté et les réglages réparés sont à écrire.
    /// </summary>
    private ReadOutcome TryRead(out AppSettings settings, out bool repaired, out string? failure)
    {
        repaired = false;
        failure = null;
        string text;
        try
        {
            if (!File.Exists(_path))
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "defaut",
                    "Réglages absents : valeurs par défaut");
                settings = new AppSettings();
                return ReadOutcome.Absent;
            }

            text = File.ReadAllText(_path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Fichier retiré entre le test et la lecture : comme absent.
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "defaut",
                "Réglages absents : valeurs par défaut");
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

        settings = Parse(text, out repaired);
        if (!repaired)
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "ok",
                "Réglages chargés (thème {Theme}, télémétrie {TelemetryEnabled})", settings.Theme, settings.TelemetryEnabled);
        }

        return ReadOutcome.Read;
    }

    /// <summary>Lecture clé par clé : une clé au mauvais type ne fait pas perdre les autres.</summary>
    private AppSettings Parse(string text, out bool repaired)
    {
        var settings = new AppSettings();

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            return Invalid(settings, ex.GetType().Name, out repaired);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Invalid(settings, "JsonValueKind." + document.RootElement.ValueKind, out repaired);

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
            _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "cle-invalide",
                "Réglages : {Count} clé(s) au mauvais type remise(s) par défaut ({Keys}), autres valeurs gardées, télémétrie {TelemetryEnabled}, ancien fichier conservé={Kept}",
                invalidKeys.Count, string.Join(",", invalidKeys), settings.TelemetryEnabled, kept);
            return settings;
        }
    }

    private AppSettings Invalid(AppSettings settings, string exType, out bool repaired)
    {
        // Contenu illisible : télémétrie coupée (jamais remise à true faute de lecture), copie mise de côté.
        settings.TelemetryEnabled = false;
        var kept = TryKeepInvalidFile();
        repaired = true;
        _logger.LogEvt(LogLevel.Warning, LogEvents.SettingsLoad, LogCategories.Settings, "invalide",
            "Réglages illisibles ({ExType}) : valeurs par défaut, télémétrie coupée, ancien fichier conservé={Kept}",
            exType, kept);
        return settings;
    }

    /// <summary>
    /// Fichier pas relu au lancement : le relire avant d'écrire. Relu → ses valeurs reprises, changements de la
    /// session rejoués par-dessus, écriture permise. Toujours impossible à ouvrir → pas d'écriture (fichier intact).
    /// </summary>
    private bool TryRereadBeforeWrite()
    {
        var outcome = TryRead(out var fromFile, out _, out var failure);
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

        // Fichier disparu entre-temps : rien à reprendre, les valeurs en mémoire (changements compris) sont écrites.
        // Jamais les valeurs par défaut d'un fichier absent : la télémétrie ne repasserait pas à true sans action.
        if (outcome == ReadOutcome.Read)
        {
            foreach (var change in _pendingChanges)
                change(fromFile);
            fromFile.Theme = AppSettings.NormalizeTheme(fromFile.Theme);
            CopyValues(fromFile, Current);
        }

        _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "relu",
            "Réglages relus avant écriture ({Outcome}) : {Count} changement(s) de la session rejoué(s)",
            outcome == ReadOutcome.Read ? "lu" : "absent", _pendingChanges.Count);
        _pendingChanges.Clear();
        _fileNotRead = false;
        return true;
    }

    private void Write()
    {
        if (_fileNotRead && !TryRereadBeforeWrite())
            return;

        var temp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(Current, Json));
            File.Move(temp, _path, overwrite: true);
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsSave, LogCategories.Settings, "ok", "Réglages écrits");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            _logger.LogEvt(LogLevel.Warning, ex, LogEvents.SettingsSave, LogCategories.Settings, "echec",
                "Écriture des réglages impossible : la modification reste en mémoire pour cette session");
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
