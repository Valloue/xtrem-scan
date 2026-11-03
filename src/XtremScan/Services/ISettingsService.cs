using XtremScan.Models;

namespace XtremScan.Services;

/// <summary>
/// Réglages de l'app, persistés en temps réel dans <c>settings.json</c>. Implémentation du modèle : <see cref="SettingsService"/>.
/// Une app qui a déjà son propre magasin de réglages (schéma versionné, migrations) l'implémente au lieu de le remplacer,
/// avec ce contrat :
/// <list type="bullet">
/// <item><see cref="Update"/> écrit tout de suite (fichier temporaire puis remplacement) ; aucune exception ne remonte à l'appelant.</item>
/// <item>Le fichier n'est jamais écrasé sans avoir été relu : chaque écriture le relit, reprend ses valeurs et ne rejoue
/// par-dessus que les changements de la session pas encore écrits, clé par clé (une autre instance de l'app a pu écrire
/// une autre clé entre-temps).</item>
/// <item>Fichier présent mais non lu (verrou, droits) ≠ fichier invalide : jamais mis de côté ni écrasé ; rien n'est écrit
/// tant qu'il ne se relit pas.</item>
/// <item>Fichier invalide : copie mise de côté (<c>.invalide</c>), valeurs par défaut ; une clé au mauvais type est remise
/// seule par défaut, les autres sont gardées.</item>
/// <item>Télémétrie (<c>TelemetryEnabled</c>) jamais remise à <c>true</c> faute de lecture (fichier non lu, invalide, ou
/// clé illisible → <c>false</c>) ; seuls un fichier absent ou une clé absente donnent le défaut <c>true</c> (rule telemetrie.md).</item>
/// </list>
/// </summary>
public interface ISettingsService
{
    AppSettings Current { get; }

    /// <summary>Levé après chaque <see cref="Update"/> (sur le thread appelant).</summary>
    event EventHandler? Changed;

    /// <summary>Applique la modification ET l'écrit tout de suite (fichier temporaire puis remplacement).</summary>
    void Update(Action<AppSettings> change);

    /// <summary>Écriture forcée (avant une installation de mise à jour, à la fermeture).</summary>
    void Save();
}
