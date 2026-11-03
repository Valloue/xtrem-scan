using System.Text.Json.Serialization;

namespace XtremScan.Models;

/// <summary>Manifeste distant <c>versions.json</c> (mise à jour automatique, D-UPDATE).</summary>
public sealed class VersionInfo
{
    public string Product { get; set; } = string.Empty;

    /// <summary>Version proposée (SemVer <c>major.minor.patch</c>).</summary>
    public string Latest { get; set; } = string.Empty;

    public string Platform { get; set; } = string.Empty;

    public List<VersionRelease> Versions { get; set; } = [];
}

/// <summary>Une entrée du tableau <c>versions</c>.</summary>
public sealed class VersionRelease
{
    public string Version { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public string Date { get; set; } = string.Empty;

    /// <summary>Chemin du Setup, relatif à <c>https://xtrem.valloue.fr/{slug}/</c> (ex. <c>downloads/files/…-Setup-1.0.0.exe</c>).</summary>
    public string File { get; set; } = string.Empty;

    public bool Available { get; set; }

    public bool Recommended { get; set; }

    public string? Notes { get; set; }

    /// <summary>SHA-256 du Setup (64 hex minuscules). Absent ou invalide → aucune installation.</summary>
    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }
}

/// <summary>Mise à jour disponible et validée (URL autorisée, SHA-256 bien formé).</summary>
public sealed class UpdateCheckResult
{
    public required string LocalVersion { get; init; }

    public required string LatestVersion { get; init; }

    /// <summary>URL HTTPS du Setup, hôte en liste autorisée.</summary>
    public required string DownloadUrl { get; init; }

    /// <summary>SHA-256 attendu, 64 hex minuscules.</summary>
    public required string Sha256 { get; init; }

    /// <summary>Emplacement du Setup dans le cache local (<c>AppPaths.Updates</c>).</summary>
    public required string CachedInstallerPath { get; init; }

    public string? Notes { get; init; }
}

/// <summary>Issue d'une demande d'installation.</summary>
public enum UpdateInstallResult
{
    /// <summary>Installeur lancé ; l'app attend qu'il la ferme (après l'UAC) pour installer.</summary>
    Started,

    /// <summary>Setup absent du cache.</summary>
    MissingInstaller,

    /// <summary>SHA-256 différent du manifeste : fichier supprimé.</summary>
    HashInvalid,

    /// <summary>Signature Authenticode absente, invalide ou d'un autre certificat que celui de la suite (D-SIGN).</summary>
    SignatureInvalid,

    /// <summary>Une activité critique est en cours : installation refusée, à refaire plus tard.</summary>
    CriticalActivity,

    /// <summary>Autorisation Windows (UAC) refusée : l'app continue.</summary>
    UacCancelled,

    /// <summary>Lancement impossible pour une autre raison.</summary>
    Failed,

    /// <summary>Installeur lancé mais arrêté sans rien installer (UAC refusée, échec) : l'app continue.</summary>
    NotInstalled
}
