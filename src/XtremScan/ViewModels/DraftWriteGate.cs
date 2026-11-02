namespace XtremScan.ViewModels;

/// <summary>Gestes qui regroupent les écritures du brouillon (une écriture au bout du geste, pas une par mouvement).</summary>
public enum DraftGesture
{
    /// <summary>Roue d'angle (appui → relâchement, annulation ou perte de capture).</summary>
    Wheel,

    /// <summary>Glisser de l'image sur la page.</summary>
    ImageDrag,

    /// <summary>Curseur Zoom (fermé 500 ms après le dernier pas).</summary>
    ZoomSlider,

    /// <summary>« Page entière » : plusieurs propriétés remises à zéro d'un coup.</summary>
    ResetCrop,

    /// <summary>Glisser d'une vignette (la liste retire puis réinsère la page).</summary>
    PageReorder,
}

/// <summary>
/// Appariement des gestes du brouillon (revue n° 14, D-1). Chaque geste est ouvert au plus une fois : un second
/// <see cref="Begin"/> du même geste (deux contacts sur la roue, deux appuis) ne compte pas, et un seul
/// <see cref="End"/> le ferme. Un <see cref="End"/> sans <see cref="Begin"/> ne fait rien. Un compteur qui ne
/// redescendrait jamais différerait toutes les écritures jusqu'à la fermeture : c'est impossible ici, puisque fermer
/// un geste le retire, quel que soit le nombre d'ouvertures.
/// Logique pure, sans interface ni disque (tests unitaires).
/// </summary>
public sealed class DraftWriteGate
{
    private readonly HashSet<DraftGesture> _open = [];

    /// <summary>Un changement attend la fin des gestes ouverts.</summary>
    public bool IsDirty { get; private set; }

    /// <summary>Au moins un geste est ouvert.</summary>
    public bool AnyOpen => _open.Count > 0;

    public bool IsOpen(DraftGesture gesture) => _open.Contains(gesture);

    /// <summary>Ouvre le geste. Faux s'il était déjà ouvert (rien n'est compté une seconde fois).</summary>
    public bool Begin(DraftGesture gesture) => _open.Add(gesture);

    /// <summary>
    /// Ferme le geste. Vrai s'il faut écrire maintenant : c'était le dernier geste ouvert et un changement attend.
    /// Faux pour un geste qui n'était pas ouvert.
    /// </summary>
    public bool End(DraftGesture gesture) => _open.Remove(gesture) && _open.Count == 0 && IsDirty;

    /// <summary>Un changement du brouillon : vrai s'il faut écrire tout de suite (aucun geste ouvert), sinon il est noté.</summary>
    public bool NoteChange()
    {
        if (_open.Count == 0)
        {
            return true;
        }

        IsDirty = true;
        return false;
    }

    /// <summary>Le brouillon vient d'être écrit : plus rien n'attend.</summary>
    public void MarkWritten() => IsDirty = false;

    /// <summary>L'écriture vient d'échouer : le changement attend encore (réessayé au prochain geste ou à la fermeture).</summary>
    public void MarkFailed() => IsDirty = true;
}
