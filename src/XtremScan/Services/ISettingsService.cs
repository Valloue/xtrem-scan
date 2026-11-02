using XtremScan.Models;

namespace XtremScan.Services;

/// <summary>
/// Réglages de l'app, persistés en temps réel dans <c>settings.json</c>. Implémentation du modèle : <see cref="SettingsService"/>.
/// Une app qui a déjà son propre magasin de réglages (schéma versionné, migrations) l'implémente au lieu de le remplacer :
/// <see cref="Update"/> écrit tout de suite (fichier temporaire puis remplacement), un fichier illisible est mis de côté,
/// aucune exception ne remonte à l'appelant.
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
