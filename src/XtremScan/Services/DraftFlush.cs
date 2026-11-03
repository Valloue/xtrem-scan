namespace XtremScan.Services;

/// <summary>
/// Écriture du brouillon à la fermeture de l'app (geste encore en attente : curseur Zoom, roue, glisser).
/// <c>ScanViewModel</c> y inscrit son <c>FlushDraft</c> à sa création ; <c>AppLifetime</c> (arrêt inscrit « brouillon » dans <c>App.OnLaunched</c>) appelle <see cref="Run"/>
/// sans résoudre ni créer de ViewModel. Le ViewModel reste enregistré par son type dans la DI : ses dépendances sont
/// contrôlées par <c>ValidateOnBuild</c> (revue n° 14, D-3).
/// </summary>
public sealed class DraftFlush
{
    private Action? _flush;

    /// <summary>Inscrit l'écriture à faire à la fermeture (la dernière inscrite compte).</summary>
    public void Register(Action flush) => _flush = flush;

    /// <summary>Écrit le brouillon en attente ; sans effet si aucun ViewModel ne s'est inscrit (page Scanner jamais ouverte).</summary>
    public void Run() => _flush?.Invoke();
}
