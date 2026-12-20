using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xtrem.Logging;
using XtremScan.Scanning;

namespace XtremScan.Services;

/// <summary>
/// Résolutions déjà annoncées par un scanner Brother, gardées dans <c>%LOCALAPPDATA%\Xtrem\XtremScan\state\scanners.json</c>.
/// Sans elles, la liste des résolutions passait de 1200 × 2400 à 300 dpi à chaque fois que le port Brother ne répondait pas.
/// Les valeurs viennent toujours d'un bail réel de cet appareil (D-SCAN-BROTHER), jamais d'une liste inventée.
/// Ni adresse IP ni nom de scanner dans le fichier : une empreinte de l'ID et du nom WIA.
/// </summary>
public sealed class ScannerMemory
{
    private const int MaxScanners = 16;
    private const int MaxDpi = 19200;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _path;

    public ScannerMemory()
        : this(Path.Combine(AppPaths.State, "scanners.json"))
    {
    }

    internal ScannerMemory(string path) => _path = path;

    /// <summary>Plafonds connus de ce scanner, ou null s'il n'a jamais répondu sur la voie haute résolution.</summary>
    public BrotherProfile? Find(string deviceId, string? deviceName)
    {
        lock (_gate)
        {
            return Load().TryGetValue(Key(deviceId, deviceName), out var entry) && entry is { IsValid: true } ? entry.ToProfile() : null;
        }
    }

    /// <summary>Garde les plafonds du dernier bail. Un fichier impossible à écrire n'empêche jamais de scanner.</summary>
    public void Remember(string deviceId, string? deviceName, BrotherProfile profile)
    {
        var entry = Entry.From(profile);
        if (!entry.IsValid)
        {
            return;
        }

        lock (_gate)
        {
            var known = Load();
            var key = Key(deviceId, deviceName);
            if (known.TryGetValue(key, out var before) && before == entry)
            {
                return;
            }

            if (known.Count >= MaxScanners && !known.ContainsKey(key))
            {
                known.Remove(known.Keys.First());
            }

            known[key] = entry;
            Save(known);
        }
    }

    internal static string Key(string deviceId, string? deviceName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceId + "\n" + (deviceName ?? "").Trim().ToUpperInvariant()));
        return Convert.ToHexString(hash, 0, 8);
    }

    private Dictionary<string, Entry?> Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, Entry?>>(File.ReadAllText(_path)) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // Cache seulement : relu comme vide, réécrit au prochain bail. Cas géré, exception non jointe (rule logs.md).
            AppLog.For(nameof(ScannerMemory)).Evt(LogEvents.ScannerMemory, LogCategories.Scan, "illisible")
                .Information("Résolutions mémorisées illisibles ({ErrorType}) : ignorées, réécrites au prochain bail", exception.GetType().Name);
            return [];
        }
    }

    private void Save(Dictionary<string, Entry?> known)
    {
        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(known, Json));
            File.Move(temporary, _path, overwrite: true);
            AppLog.For(nameof(ScannerMemory)).Evt(LogEvents.ScannerMemory, LogCategories.Scan, "ok")
                .Debug("Résolutions du scanner mémorisées ({Count} scanner(s))", known.Count);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.For(nameof(ScannerMemory)).Evt(LogEvents.ScannerMemory, LogCategories.Scan, "echec")
                .Warning(exception, "Résolutions du scanner impossibles à mémoriser : la liste dépendra de sa réponse au prochain lancement");
        }
    }

    internal sealed record Entry(int MinX, int MinY, int MaxX, int MaxY, int GrayMaxX, int GrayMaxY)
    {
        // Fichier modifiable à la main : des valeurs absurdes ne doivent pas devenir des choix de résolution.
        [JsonIgnore]
        public bool IsValid =>
            InRange(MinX) && InRange(MinY) && InRange(MaxX) && InRange(MaxY) && InRange(GrayMaxX) && InRange(GrayMaxY)
            && MinX <= MaxX && MinY <= MaxY && MinX <= GrayMaxX && MinY <= GrayMaxY;

        public static Entry From(BrotherProfile profile) =>
            new(profile.MinX, profile.MinY, profile.MaxX, profile.MaxY, profile.GrayMaxX, profile.GrayMaxY);

        public BrotherProfile ToProfile() => new()
        {
            MinX = MinX,
            MinY = MinY,
            MaxX = MaxX,
            MaxY = MaxY,
            GrayMaxX = GrayMaxX,
            GrayMaxY = GrayMaxY,
        };

        private static bool InRange(int dpi) => dpi is > 0 and <= MaxDpi;
    }
}
