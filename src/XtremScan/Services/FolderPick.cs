using Microsoft.Extensions.Logging;
using Xtrem.Logging;

namespace XtremScan.Services;

/// <summary>
/// Choix d'un dossier par le sélecteur de Windows, sans exception vers l'appelant (tests n° 23, D-2).
/// <para>
/// <c>FolderPicker.PickSingleFolderAsync</c> peut lever une exception au lieu de rendre un dossier : un dossier que
/// le sélecteur refuse (constaté : dossier sous <c>%LOCALAPPDATA%\Temp</c>, <c>COMException 0x80004005</c>), fenêtre
/// indisponible. L'échec est rattrapé ici, là où il naît : une ligne <c>SCAN-UI-005</c> en WARN (avec l'exception,
/// sans le chemin choisi), et l'appelant reçoit <see cref="Outcome.Failed"/> pour afficher
/// <see cref="FailedMessage"/> sans rien enregistrer.
/// </para>
/// </summary>
internal static class FolderPick
{
    /// <summary>Message affiché quand le sélecteur échoue (InfoBar d'erreur de la page Scanner).</summary>
    public const string FailedMessage =
        "Ce dossier n'a pas pu être choisi. Rien n'a été enregistré : choisissez un autre dossier, par exemple dans Documents.";

    /// <summary>Issue du sélecteur : dossier choisi, choix annulé, ou sélecteur en échec.</summary>
    internal readonly record struct Outcome(string? Path, bool Failed)
    {
        /// <summary>Sélecteur fermé sans dossier, sans erreur.</summary>
        public bool Cancelled => !Failed && string.IsNullOrWhiteSpace(Path);
    }

    /// <summary>
    /// Ouvre le sélecteur (<paramref name="pick"/>) et rend son issue. Aucune exception ne sort.
    /// <paramref name="purpose"/> : à quoi sert le dossier (<c>pdf</c>, <c>scan</c>), écrit au journal.
    /// </summary>
    public static async Task<Outcome> PickAsync(Func<Task<string?>> pick, ILogger logger, string purpose)
    {
        try
        {
            var path = await pick();
            return new Outcome(path, false);
        }
        catch (Exception exception)
        {
            // Pas de chemin au journal : le dossier choisi n'est pas nécessaire au diagnostic (rule xtremscan.md).
            logger.LogEvt(LogLevel.Warning, exception, LogEvents.FolderPick, LogCategories.Ui, "refuse",
                "Sélecteur de dossier en échec ({Purpose}) : dossier non utilisable, rien n'est enregistré", purpose);
            return new Outcome(null, true);
        }
    }
}
