using System.Diagnostics;
using Xtrem.Logging;

namespace XtremScan.Services;

/// <summary>
/// Nettoyage de <c>%LOCALAPPDATA%\Xtrem\XtremScan\preview</c> au démarrage (les fichiers temporaires de l'app ne
/// restent pas sur le disque). Le dossier reçoit les aperçus (<c>apercu-*.jpg</c>) et la copie d'affichage pleine
/// résolution d'un scan exporté en PDF / PNG / TIFF (<c>scan-*.jpg</c>) ; rien ne les relit après coup : le brouillon
/// est dans <c>document\</c> (<see cref="DraftStore"/>).
/// <para>Règle (un fichier n'est supprimé que si toutes ces conditions tiennent) :</para>
/// <list type="number">
/// <item>aucune autre instance de l'app ne tourne (n'importe quelle session) : sinon rien n'est touché, elle peut
/// afficher ou écrire un de ces fichiers ;</item>
/// <item>fichier posé directement dans <c>preview\</c> (sous-dossiers jamais parcourus) ;</item>
/// <item>pas un lien (point d'analyse : lien symbolique…) : l'ouverture suivrait le lien et supprimerait sa cible ;</item>
/// <item>fichier non cité par le document en cours (chemins des pages du brouillon) ;</item>
/// <item>dernière écriture antérieure au démarrage de ce process : un fichier écrit depuis (scan lancé pendant le
/// nettoyage, instance démarrée entre-temps) reste ;</item>
/// <item>fichier ouvrable sans aucun partage : la suppression passe par une ouverture exclusive avec
/// <see cref="FileOptions.DeleteOnClose"/> ; un fichier ouvert ailleurs (lecture, écriture, autre instance) reste.</item>
/// </list>
/// Un fichier en lecture seule qui remplit ces conditions perd cet attribut puis est supprimé (le dossier est à l'app,
/// comme <c>settings.json</c> pour <c>SettingsService</c>) ; s'il ne s'ouvre pas, l'attribut lui est rendu.
/// Hors du thread UI, jamais bloquant ; aucune exception ne sort.
/// </summary>
public static class PreviewCleanup
{
    /// <summary>Bilan d'un passage.</summary>
    public sealed record Result(
        bool FolderMissing,
        int Deleted,
        long BytesFreed,
        int Kept,
        int Locked,
        int Failed,
        Exception? FirstFailure,
        int Links = 0);

    /// <summary>
    /// Lance le nettoyage en fond, après le chargement du brouillon. <paramref name="documentFiles"/> : chemins des
    /// pages du document en cours (gardés même s'ils étaient un jour dans <c>preview\</c>).
    /// </summary>
    public static Task StartAsync(IReadOnlyCollection<string> documentFiles)
    {
        var processStartUtc = ProcessStartUtc();
        return Task.Run(() => Run(AppPaths.Preview, documentFiles, processStartUtc));
    }

    private static void Run(string directory, IReadOnlyCollection<string> documentFiles, DateTime processStartUtc)
    {
        var log = AppLog.For(nameof(PreviewCleanup));
        try
        {
            if (OtherInstanceRunning())
            {
                log.Evt(LogEvents.PreviewCleanup, LogCategories.App, "autre-instance")
                    .Debug("Aperçus non nettoyés : une autre instance de l'app est ouverte");
                return;
            }

            var clock = Stopwatch.StartNew();
            var result = Clean(directory, documentFiles, processStartUtc);
            if (result.FolderMissing)
            {
                log.Evt(LogEvents.PreviewCleanup, LogCategories.App, "absent").Debug("Aperçus : aucun dossier, rien à nettoyer");
                return;
            }

            // INFO seulement si quelque chose a été supprimé ou a échoué ; sinon DEBUG (rien à dire à chaque lancement).
            var level = result.Deleted > 0 || result.Failed > 0 ? Serilog.Events.LogEventLevel.Information : Serilog.Events.LogEventLevel.Debug;
            log.Evt(LogEvents.PreviewCleanup, LogCategories.App, "ok").ForContext("DurationMs", clock.ElapsedMilliseconds)
                .Write(level, "Aperçus nettoyés : {Deleted} fichier(s), {Bytes} octets libérés, {Kept} gardé(s) dont {Locked} ouvert(s) ailleurs et {Links} lien(s)",
                    result.Deleted, result.BytesFreed, result.Kept, result.Locked, result.Links);
            if (result.Failed > 0)
            {
                // Une seule ligne pour tous les échecs, sans nom ; le chemin du message .NET est masqué par le module.
                log.Evt(LogEvents.PreviewCleanup, LogCategories.App, "echec")
                    .Warning(result.FirstFailure, "Aperçus : {Failed} fichier(s) impossible(s) à supprimer, ils restent", result.Failed);
            }
        }
        catch (Exception exception)
        {
            log.Evt(LogEvents.PreviewCleanup, LogCategories.App, "echec")
                .Warning(exception, "Nettoyage des aperçus interrompu, nouvel essai au prochain lancement");
        }
    }

    /// <summary>
    /// Supprime de <paramref name="directory"/> les fichiers non cités par <paramref name="documentFiles"/>, écrits
    /// avant <paramref name="notAfterUtc"/> et ouvrables sans partage (règle de la classe, sauf la condition « autre
    /// instance », vérifiée par l'appelant).
    /// </summary>
    internal static Result Clean(string directory, IReadOnlyCollection<string> documentFiles, DateTime notAfterUtc)
    {
        if (!Directory.Exists(directory))
        {
            return new Result(true, 0, 0, 0, 0, 0, null);
        }

        var referenced = new HashSet<string>(
            documentFiles.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath),
            StringComparer.OrdinalIgnoreCase);
        int deleted = 0, kept = 0, locked = 0, failed = 0, links = 0;
        long bytes = 0;
        Exception? firstFailure = null;

        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            FileInfo? readOnlyCleared = null;
            try
            {
                var info = new FileInfo(path);
                if (IsLink(info.Attributes))
                {
                    // Lien : jamais ouvert (DeleteOnClose suivrait le lien et supprimerait la cible).
                    kept++;
                    links++;
                    continue;
                }

                if (referenced.Contains(Path.GetFullPath(path)) || info.LastWriteTimeUtc >= notAfterUtc)
                {
                    kept++;
                    continue;
                }

                var length = info.Length;
                if (info.IsReadOnly)
                {
                    // Aperçu de l'app en lecture seule : l'attribut est retiré (rendu plus bas si la suppression échoue),
                    // sinon le même échec reviendrait à chaque lancement.
                    info.IsReadOnly = false;
                    readOnlyCleared = info;
                }

                // Ouverture exclusive : échoue si le fichier est ouvert ailleurs ; supprimé à la fermeture sinon.
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                }

                readOnlyCleared = null;
                deleted++;
                bytes += length;
            }
            catch (IOException exception) when (IsSharingViolation(exception))
            {
                kept++;
                locked++;
            }
            catch (FileNotFoundException)
            {
                // Supprimé entre-temps par quelqu'un d'autre : rien à faire.
                readOnlyCleared = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                kept++;
                failed++;
                firstFailure ??= exception;
            }
            finally
            {
                RestoreReadOnly(readOnlyCleared);
            }
        }

        return new Result(false, deleted, bytes, kept, locked, failed, firstFailure, links);
    }

    /// <summary>Point d'analyse (lien symbolique, etc.) : jamais supprimé par le nettoyage.</summary>
    internal static bool IsLink(FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0;

    private static void RestoreReadOnly(FileInfo? info)
    {
        if (info is null)
        {
            return;
        }

        try
        {
            info.Refresh();
            if (info.Exists)
            {
                info.IsReadOnly = true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Attribut non rendu : le fichier reste sans lecture seule, sans autre effet.
        }
    }

    // ERROR_SHARING_VIOLATION (32) et ERROR_LOCK_VIOLATION (33).
    private static bool IsSharingViolation(IOException exception) =>
        (exception.HResult & 0xFFFF) is 32 or 33;

    private static DateTime ProcessStartUtc()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return self.StartTime.ToUniversalTime();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Heure de démarrage illisible : borne prudente (rien d'écrit dans la dernière heure n'est supprimé).
            return DateTime.UtcNow.AddHours(-1);
        }
    }

    private static bool OtherInstanceRunning()
    {
        using var self = Process.GetCurrentProcess();
        var others = Process.GetProcessesByName(self.ProcessName);
        try
        {
            return others.Any(process => process.Id != self.Id);
        }
        finally
        {
            foreach (var process in others)
            {
                process.Dispose();
            }
        }
    }
}
