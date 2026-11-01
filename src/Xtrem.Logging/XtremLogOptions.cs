using Serilog.Events;

namespace Xtrem.Logging;

/// <summary>Paramètres propres à l'app. Tout le reste du comportement est commun à la suite.</summary>
public sealed class XtremLogOptions
{
    /// <summary>Nom du produit sans espace, identique à l'assembly (ex. <c>XtremExemple</c>).</summary>
    public required string AppName { get; init; }

    /// <summary>Préfixe des codes d'événement (ex. <c>EXEM</c> → <c>EXEM-LIFE-001</c>).</summary>
    public required string EventPrefix { get; init; }

    /// <summary>Canal (<c>stable</c>, <c>dev</c>…). Par défaut : <c>dev</c> si la version a un suffixe <c>-</c>, sinon <c>stable</c>.</summary>
    public string? Channel { get; init; }

    /// <summary>Dossier des journaux. Par défaut <c>%LOCALAPPDATA%\Xtrem\{App}\logs</c> — ne le changer que pour les tests.</summary>
    public string? LogDirectory { get; init; }

    /// <summary>Racine des sources, remplacée par <c>&lt;src&gt;</c> dans les traces. Par défaut : déduite du fichier appelant (dossier du .sln).</summary>
    public string? SourceRoot { get; init; }

    /// <summary>Nom de l'exe cherché dans le journal Windows (arrêt non intercepté). Par défaut : le process courant.</summary>
    public string? ExeName { get; init; }

    /// <summary>Niveau minimal. Par défaut : Debug (journal détaillé toujours actif). <c>XTREM_LOG_LEVEL</c> l'emporte.</summary>
    public LogEventLevel? MinimumLevel { get; init; }

    public int RetainedFiles { get; init; } = 14;

    /// <summary>Envoi au serveur d'analyse (D-TELEMETRIE). Null ou sans jeton : rien n'est envoyé.</summary>
    public XtremTelemetryOptions? Telemetry { get; init; }
}
