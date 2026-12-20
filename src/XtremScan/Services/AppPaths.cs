namespace XtremScan.Services;

/// <summary>
/// Identité et emplacements de l'app. Rule stockage-local : tout ce que l'app garde pour elle va dans
/// <c>%LOCALAPPDATA%\Xtrem\XtremScan</c>, obtenu par <c>SpecialFolder.LocalApplicationData</c> (jamais de chemin en dur).
/// Base = référence Commun ; ajouts de l'app : <see cref="Preview"/>, <see cref="Document"/>, <see cref="LegacyRoot"/>.
/// </summary>
public static class AppPaths
{
    /// <summary>Nom technique (assembly, dossier local, User-Agent).</summary>
    public const string AppName = "XtremScan";

    /// <summary>Nom affiché.</summary>
    public const string ProductName = "Xtrem Scan";

    /// <summary>Page de l'app sur le site (lien de la page À propos).</summary>
    public const string Website = "https://xtrem.valloue.fr/xtremscan/";

    /// <summary><c>%LOCALAPPDATA%\Xtrem\XtremScan</c></summary>
    public static string Root => Xtrem.Logging.LogPaths.Root(AppName);

    /// <summary>Journaux (<c>log-*.txt</c>, <c>log-*.clef</c>), écrits par le module Xtrem.Logging.</summary>
    public static string Logs => Xtrem.Logging.LogPaths.Logs(AppName);

    /// <summary>Cache des Setups de mise à jour.</summary>
    public static string Updates => Path.Combine(Root, "updates");

    /// <summary>Réglages persistés.</summary>
    public static string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>État gardé entre deux lancements (résolutions déjà annoncées par un scanner, propre à l'app).</summary>
    public static string State => Path.Combine(Root, "state");

    /// <summary>Aperçus basse résolution et copies d'affichage des scans (propre à l'app).</summary>
    public static string Preview => Path.Combine(Root, "preview");

    /// <summary>Brouillon PDF : pages JPEG et <c>session.json</c>, jusqu'à Nouveau document (propre à l'app, D-SCAN-DOCUMENT).</summary>
    public static string Document => Path.Combine(Root, "document");

    /// <summary>
    /// Ancien dossier de données (avant le socle, jusqu'à 0.11.5) : <c>%LOCALAPPDATA%\XtremScan</c>, sans le segment
    /// <c>Xtrem</c>. Lu une fois par <see cref="LegacyDataMigration"/>, jamais écrit ni supprimé.
    /// </summary>
    public static string LegacyRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);

    // Pas de création de dossiers d'avance (revue n° 14, D-2) : chaque usage crée le sien au moment d'écrire
    // (journaux : le module ; réglages : SettingsService ; Preview / Document : écriture du scan et du brouillon).
}
