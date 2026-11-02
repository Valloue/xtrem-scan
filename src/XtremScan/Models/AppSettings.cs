using System.Text.Json.Serialization;

namespace XtremScan.Models;

/// <summary>
/// Réglages persistés dans <c>settings.json</c> (<see cref="Services.AppPaths.SettingsFile"/>).
/// Ajouter ici les réglages propres à l'app ; une valeur absente du fichier prend la valeur par défaut.
/// Base = référence Commun ; ajouts de l'app : les cinq derniers choix de scan, sous leurs noms JSON d'avant
/// (0.11.x, écrits en PascalCase) pour qu'un ancien <c>settings.json</c> soit relu et réécrit sans rien perdre.
/// </summary>
public sealed class AppSettings
{
    public const string ThemeSystem = "system";
    public const string ThemeLight = "light";
    public const string ThemeDark = "dark";

    /// <summary>
    /// Thème de l'interface : <c>system</c> | <c>light</c> | <c>dark</c>. Sombre par défaut pour Xtrem Scan
    /// (Q21 de la grosse mise à jour : l'app était toujours sombre avant 0.12.0).
    /// </summary>
    public string Theme { get; set; } = ThemeDark;

    /// <summary>
    /// Envoi de télémétrie autorisé (D-TELEMETRIE, rule telemetrie.md) : tout le journal (détaillé compris) ou rien.
    /// À relire avant chaque envoi. Le journal local, toujours détaillé, n'est pas concerné.
    /// </summary>
    public bool TelemetryEnabled { get; set; } = true;

    /// <summary>Le bandeau de bienvenue a déjà été montré (clé du modèle ; Xtrem Scan n'a pas de page Accueil, D-UI-SHELL).</summary>
    public bool FirstRunCompleted { get; set; }

    /// <summary>Dernier scanner choisi (ID WIA).</summary>
    [JsonPropertyName("LastDeviceId")]
    public string? LastDeviceId { get; set; }

    /// <summary>Dernier format choisi (JPEG, PDF, PNG, TIFF ou format du pilote).</summary>
    [JsonPropertyName("LastFormatId")]
    public string? LastFormatId { get; set; }

    /// <summary>Dernière résolution horizontale choisie (dpi) ; absente → maximum optique au départ (D-SCAN-DOCUMENT).</summary>
    [JsonPropertyName("LastDpiX")]
    public int? LastDpiX { get; set; }

    /// <summary>Dernière résolution verticale choisie (dpi).</summary>
    [JsonPropertyName("LastDpiY")]
    public int? LastDpiY { get; set; }

    /// <summary>Dernier mode couleur choisi (valeur WIA ou Brother).</summary>
    [JsonPropertyName("LastColorMode")]
    public int? LastColorMode { get; set; }

    /// <summary>Ramène un thème inconnu à <c>system</c>.</summary>
    public static string NormalizeTheme(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        ThemeLight => ThemeLight,
        ThemeDark => ThemeDark,
        _ => ThemeSystem
    };
}
