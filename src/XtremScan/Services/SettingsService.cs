using System.Text.Json;
using Microsoft.Extensions.Logging;
using Xtrem.Logging;

namespace XtremScan.Services;

/// <summary>
/// Réglages de l'app (<c>settings.json</c>), écrits à chaque changement.
/// Grosse mise à jour : journal du module au lot D3 ; remplacé par le <c>SettingsService</c> de la référence au lot D5.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ILogger<SettingsService> _logger;
    private SettingsFile _file;

    public SettingsService(ILogger<SettingsService> logger)
    {
        _logger = logger;
        _path = AppPaths.SettingsFile;
        _file = Load();
    }

    public string? LastFormatId
    {
        get
        {
            lock (_gate)
            {
                return _file.LastFormatId;
            }
        }
        set
        {
            lock (_gate)
            {
                _file.LastFormatId = value;
                Save();
            }
        }
    }

    public int? LastDpiX
    {
        get
        {
            lock (_gate)
            {
                return _file.LastDpiX;
            }
        }
        set
        {
            lock (_gate)
            {
                _file.LastDpiX = value;
                Save();
            }
        }
    }

    public int? LastDpiY
    {
        get
        {
            lock (_gate)
            {
                return _file.LastDpiY;
            }
        }
        set
        {
            lock (_gate)
            {
                _file.LastDpiY = value;
                Save();
            }
        }
    }

    public int? LastColorMode
    {
        get
        {
            lock (_gate)
            {
                return _file.LastColorMode;
            }
        }
        set
        {
            lock (_gate)
            {
                _file.LastColorMode = value;
                Save();
            }
        }
    }

    public string? LastDeviceId
    {
        get
        {
            lock (_gate)
            {
                return _file.LastDeviceId;
            }
        }
        set
        {
            lock (_gate)
            {
                _file.LastDeviceId = value;
                Save();
            }
        }
    }

    private SettingsFile Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "defaut",
                    "Réglages absents : valeurs par défaut");
                return new SettingsFile();
            }

            var json = File.ReadAllText(_path);
            var file = JsonSerializer.Deserialize<SettingsFile>(json) ?? new SettingsFile();
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsLoad, LogCategories.Settings, "ok",
                "Réglages chargés (scanner mémorisé {HasDevice}, dpi mémorisé {HasDpi})",
                file.LastDeviceId is not null, file.LastDpiX is not null);
            return file;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogEvt(LogLevel.Warning, exception, LogEvents.SettingsLoad, LogCategories.Settings, "invalide",
                "Réglages illisibles : valeurs par défaut");
            return new SettingsFile();
        }
    }

    private void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(_file, new JsonSerializerOptions { WriteIndented = true });
            // Dossier créé au moment d'écrire (plus de création d'avance, revue n° 14, D-2).
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, _path, overwrite: true);
            _logger.LogEvt(LogLevel.Debug, LogEvents.SettingsSave, LogCategories.Settings, "ok", "Réglages écrits");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Comportement d'avant gardé : l'appelant voit l'échec. Seule la ligne de journal s'ajoute.
            _logger.LogEvt(LogLevel.Warning, exception, LogEvents.SettingsSave, LogCategories.Settings, "echec",
                "Écriture des réglages impossible");
            throw;
        }
    }

    private sealed class SettingsFile
    {
        public string? LastDeviceId { get; set; }

        public string? LastFormatId { get; set; }

        public int? LastDpiX { get; set; }

        public int? LastDpiY { get; set; }

        public int? LastColorMode { get; set; }
    }
}
