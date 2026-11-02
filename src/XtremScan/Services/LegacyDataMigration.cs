using System.Text.Json;
using Xtrem.Logging;
using ISerilogLogger = Serilog.ILogger;

namespace XtremScan.Services;

/// <summary>
/// Copie unique des données d'avant le socle (<see cref="AppPaths.LegacyRoot"/>, <c>%LOCALAPPDATA%\XtremScan</c>) vers
/// <see cref="AppPaths.Root"/> (rule stockage-local). Gabarit du skill grosse-maj (Commun), lot D4.
/// Repris (décision Q4 de la grosse mise à jour) : <c>settings.json</c> et le brouillon <c>document\</c> ; <c>preview\</c>
/// (copies d'affichage) et <c>logs\</c> (ancien journal) restent où ils sont.
/// Ne remplace jamais un fichier existant, ne supprime rien (l'ancien dossier reste en place), ne lit jamais
/// le contenu d'un fichier (copie binaire, par un fichier <c>.part</c> renommé ensuite : une copie coupée n'est jamais
/// prise pour un fichier complet). Marqueur <c>migration-legacy.json</c> : posé après succès, ou quand il n'y a rien à
/// reprendre ; absent après un échec → nouvelle tentative au lancement suivant, sans rien écraser.
/// Une ligne de journal par issue (au plus 2 INFO par action, rule logs), sans chemin ni contenu.
/// Propre à l'app : <see cref="Run"/> rend faux après un échec, pour le bandeau de <c>MainWindow</c> (R-2, réponse de
/// l'utilisateur du 2026-11-02 « Bandeau discret »).
/// </summary>
internal static class LegacyDataMigration
{
    private const string MarkerName = "migration-legacy.json";

    /// <summary>
    /// À appeler une fois au démarrage, après <c>Session.Open()</c> et avant la lecture des réglages.
    /// Faux si la copie a échoué (bandeau d'avertissement, nouvel essai au lancement suivant) ; vrai sinon.
    /// </summary>
    public static bool Run(ISerilogLogger log)
    {
        var marker = Path.Combine(AppPaths.Root, MarkerName);
        if (File.Exists(marker))
        {
            log.Evt(LogEvents.DataMigration, LogCategories.App, "deja-fait")
                .Debug("Anciennes données : copie déjà faite (marqueur présent)");
            return true;
        }

        var evt = log.Evt(LogEvents.DataMigration, LogCategories.App);
        if (!Directory.Exists(AppPaths.LegacyRoot))
        {
            evt.ForContext("Result", "rien").Debug("Anciennes données : aucun ancien dossier, rien à reprendre");
            WriteMarker(log, marker, copied: 0);
            return true;
        }

        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var copied = 0;
            var skipped = 0;

            CopyFile(Path.Combine(AppPaths.LegacyRoot, "settings.json"), AppPaths.SettingsFile, ref copied, ref skipped);
            // session.json cite les pages JPEG du brouillon : copié après elles (R-1, revue n° 14).
            CopyDirectory(Path.Combine(AppPaths.LegacyRoot, "document"), AppPaths.Document, ref copied, ref skipped, "session.json");

            WriteMarker(log, marker, copied);
            evt.ForContext("Result", "ok").Information(
                "Anciennes données copiées vers le dossier Xtrem : {Copied} fichier(s), {Skipped} déjà présent(s)",
                copied, skipped);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pas de marqueur : nouvelle tentative au prochain lancement ; l'app démarre avec ce qui est déjà au nouvel endroit.
            evt.ForContext("Result", "echec").Error(ex, "Copie des anciennes données impossible, nouvel essai au prochain lancement");
            return false;
        }
    }

    internal static void CopyFile(string source, string destination, ref int copied, ref int skipped)
    {
        if (!File.Exists(source))
            return;

        if (File.Exists(destination))
        {
            skipped++;
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = destination + ".part";
        ClearReadOnly(partial);
        File.Copy(source, partial, overwrite: true);
        // File.Copy garde l'attribut lecture seule de l'ancien fichier : retiré, sinon l'app ne pourrait plus réécrire
        // la copie (réglages, brouillon). Retiré aussi d'un .part laissé par un essai coupé, que File.Copy n'écraserait pas.
        ClearReadOnly(partial);
        try
        {
            File.Move(partial, destination, overwrite: false);
        }
        catch (IOException) when (File.Exists(destination))
        {
            // Apparu entre-temps (autre instance) : l'existant est gardé, la copie partielle retirée.
            File.Delete(partial);
            skipped++;
            return;
        }

        copied++;
    }

    private static void ClearReadOnly(string path)
    {
        if (!File.Exists(path))
            return;
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    /// <param name="indexFiles">Noms des fichiers qui citent les autres (index, sommaire) : copiés en dernier.</param>
    internal static void CopyDirectory(string source, string destination, ref int copied, ref int skipped, params string[] indexFiles)
    {
        if (!Directory.Exists(source))
            return;

        foreach (var file in OrderForCopy(Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories), indexFiles))
        {
            var relative = Path.GetRelativePath(source, file);
            CopyFile(file, Path.Combine(destination, relative), ref copied, ref skipped);
        }
    }

    /// <summary>
    /// Ordre de copie d'un dossier : restes d'une écriture interrompue (<c>.tmp</c>, <c>.part</c>) retirés, fichiers
    /// ordinaires d'abord, index (<paramref name="indexFiles"/>, nom sans dossier) en dernier. Une copie coupée au milieu
    /// ne laisse donc jamais un index qui cite des fichiers absents : l'app le réécrirait sans eux, et le réessai
    /// (« déjà présent ») ne les y remettrait plus.
    /// </summary>
    internal static IReadOnlyList<string> OrderForCopy(IEnumerable<string> files, IReadOnlyCollection<string> indexFiles)
    {
        var kept = files
            .Where(file => !file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .ToList();
        bool IsIndex(string file) => indexFiles.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase);
        return kept.Where(file => !IsIndex(file)).Concat(kept.Where(IsIndex)).ToList();
    }

    private static void WriteMarker(ISerilogLogger log, string path, int copied)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new { doneUtc = DateTime.UtcNow, copied }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Marqueur impossible : la copie se rejouera au prochain lancement, sans rien écraser.
            log.Evt(LogEvents.DataMigration, LogCategories.App, "marqueur-echec")
                .Warning(ex, "Marqueur de copie des anciennes données impossible à écrire, copie rejouée au prochain lancement");
        }
    }
}
