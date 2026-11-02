namespace XtremScan.Services;

/// <summary>
/// Ce que le démarrage doit signaler à l'utilisateur dans <c>MainWindow</c>.
/// <paramref name="LegacyDataFailed"/> : la copie des anciennes données (<see cref="LegacyDataMigration"/>) a échoué ;
/// bandeau d'avertissement discret, fermable, nouvel essai au lancement suivant (réponse de l'utilisateur du 2026-11-02).
/// </summary>
public sealed record StartupNotices(bool LegacyDataFailed);
