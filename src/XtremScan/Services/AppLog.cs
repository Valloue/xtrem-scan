using Serilog;

namespace XtremScan.Services;

/// <summary>
/// Accès au journal du module Xtrem.Logging pour les classes statiques (sans DI).
/// <c>Log.Logger</c> est posé par <c>XtremLog.Initialize</c> (App) : fichiers <c>log-*.txt</c> / <c>.clef</c>
/// dans <c>%LOCALAPPDATA%\Xtrem\XtremScan\logs</c>. Aucun réglage de journal ici (grosse mise à jour, Q6).
/// Code d'événement en propriété : <c>AppLog.For(...).Evt(LogEvents.X, LogCategories.Y)</c>.
/// Ne jamais journaliser le texte reconnu par l'OCR.
/// </summary>
public static class AppLog
{
    public static ILogger For(string source) => Log.Logger.ForContext("SourceContext", source);
}
