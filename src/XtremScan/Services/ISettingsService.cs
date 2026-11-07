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
/// <item>Une coupure de la télémétrie survit à un fichier qu'on ne peut pas écrire (rule telemetrie.md) : écriture réessayée
/// seule ; d'ici là, un fichier témoin voisin la garde pour les autres instances et le lancement suivant. Sinon, l'utilisateur
/// est prévenu (<see cref="TelemetryChoiceNotSaved"/>) et cette fenêtre n'envoie plus rien. Une réactivation retire le témoin ;
/// s'il ne se retire pas, le choix reste en attente, l'utilisateur est prévenu et rien ne part.</item>
/// </list>
/// </summary>
public interface ISettingsService
{
    AppSettings Current { get; }

    /// <summary>
    /// Vrai : le choix de télémétrie ne tient pas au-delà de cette fenêtre, et la page Réglages prévient l'utilisateur. Soit
    /// une coupure écrite nulle part (ni réglages, ni témoin) : perdue au lancement suivant. Soit une réactivation que le
    /// témoin retient (il ne se retire pas) : coupée de nouveau au lancement suivant. Dans les deux cas, cette fenêtre n'envoie rien.
    /// </summary>
    bool TelemetryChoiceNotSaved { get; }

    /// <summary>
    /// Levé après chaque <see cref="Update"/> (sur le thread appelant), et quand une valeur change sans <see cref="Update"/> :
    /// choix relu dans le fichier par <see cref="ReadTelemetryChoice"/> ou écriture reprise seule (sur un autre thread :
    /// un abonné qui touche l'interface repasse par son fil).
    /// </summary>
    event EventHandler? Changed;

    /// <summary>Applique la modification ET l'écrit tout de suite (fichier temporaire puis remplacement).</summary>
    void Update(Action<AppSettings> change);

    /// <summary>Écriture forcée (avant une installation de mise à jour, à la fermeture).</summary>
    void Save();

    /// <summary>
    /// Choix de télémétrie en vigueur, relu dans le fichier : appelé par le module avant chaque envoi (rule telemetrie.md,
    /// branché sur <c>host.Telemetry.IsEnabled</c>). Un choix de cette session pas encore écrit passe avant le témoin d'une
    /// coupure en attente, et le témoin avant le fichier ; une autre instance de l'app peut avoir écrit le fichier entre-temps.
    /// <c>null</c> : fichier présent mais impossible à ouvrir (verrou, droits), ou réactivation que le témoin retient : choix
    /// inconnu pour l'instant, le module n'envoie rien et ne supprime rien. Aucune exception, aucune écriture.
    /// </summary>
    bool? ReadTelemetryChoice();
}
