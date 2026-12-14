using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using ISerilogLogger = Serilog.ILogger;

namespace Xtrem.Logging;

/// <summary>
/// Code d'événement, catégorie, résultat… toujours en PROPRIÉTÉS, jamais dans le texte du message.
/// </summary>
public static class XtremLogExtensions
{
    /// <summary>Logger Serilog marqué d'un code d'événement : <c>log.Evt("EXEM-WINV-001", "usage").Information("…")</c>.</summary>
    public static ISerilogLogger Evt(this ISerilogLogger log, string code, string category, string? result = null)
    {
        var tagged = log.ForContext("EventCode", code).ForContext("Category", category);
        return result is null ? tagged : tagged.ForContext("Result", result);
    }

    /// <summary>Même chose pour <c>Microsoft.Extensions.Logging.ILogger&lt;T&gt;</c> (via une portée).</summary>
    public static void LogEvt(
        this Microsoft.Extensions.Logging.ILogger log,
        LogLevel level,
        string code,
        string category,
        string? result,
        string template,
        params object?[] args) =>
        LogEvt(log, level, null, code, category, result, template, args);

#pragma warning disable CA2254 // Le modèle est fourni par l'appelant (constante chez lui)
    public static void LogEvt(
        this Microsoft.Extensions.Logging.ILogger log,
        LogLevel level,
        Exception? exception,
        string code,
        string category,
        string? result,
        string template,
        params object?[] args)
    {
        var scope = new Dictionary<string, object?>
        {
            ["EventCode"] = code,
            ["Category"] = category
        };
        if (result is not null)
            scope["Result"] = result;

        using (log.BeginScope(scope))
            log.Log(level, exception, template, args);
    }
#pragma warning restore CA2254
}

/// <summary>
/// Opération suivie de bout en bout : début → succès ou échec, durée, même ID de corrélation,
/// et issue de chaque reprise (« une reprise est tentée » est toujours suivie de son résultat).
/// </summary>
public sealed class LogOperation
{
    private readonly ISerilogLogger _log;
    private readonly string _name;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private LogOperation(ISerilogLogger log, string code, string category, string name)
    {
        _name = name;
        CorrelationId = Guid.NewGuid().ToString("N")[..8];
        _log = log.ForContext("EventCode", code)
            .ForContext("Category", category)
            .ForContext("CorrelationId", CorrelationId)
            .ForContext("Operation", name);
    }

    public string CorrelationId { get; }

    /// <summary><paramref name="name"/> : libellé court, sans valeur variable (ex. « Capture presse-papiers »).</summary>
    public static LogOperation Begin(ISerilogLogger log, string code, string category, string name)
    {
        var operation = new LogOperation(log, code, category, name);
        operation._log.ForContext("Result", "debut").Information("{Operation} : début");
        return operation;
    }

    public void Succeed(string result = "ok") =>
        _log.ForContext("Result", result).ForContext("DurationMs", _clock.ElapsedMilliseconds)
            .Information("{Operation} : succès");

    public void Fail(Exception? exception, string reason, LogEventLevel level = LogEventLevel.Error) =>
        _log.ForContext("Result", "echec").ForContext("DurationMs", _clock.ElapsedMilliseconds)
            .Write(level, exception, "{Operation} : échec ({Reason})", _name, reason);

    /// <summary>
    /// Une reprise va être tentée. À faire suivre de <see cref="RetryOutcome"/>. DEBUG (module 1.4.8) : une reprise
    /// intermédiaire n'est pas encore un échec, son issue normale est la réussite ; l'échec final passe par
    /// <see cref="Fail"/> (WARN / ERROR), la réussite par <see cref="RetryOutcome"/> (INFO).
    /// </summary>
    public void Retry(int attempt, string reason) =>
        _log.ForContext("Result", "reprise")
            .Debug("{Operation} : reprise {Attempt} ({Reason})", _name, attempt, reason);

    /// <summary>
    /// Issue d'une reprise : réussie → INFO (retour à la normale de l'opération) ; échouée → DEBUG (module 1.4.8 :
    /// échec intermédiaire, d'autres reprises ou l'échec final <see cref="Fail"/> suivent ; le récap des journaux
    /// ne doit retenir que l'échec final).
    /// </summary>
    public void RetryOutcome(int attempt, bool succeeded)
    {
        var log = _log.ForContext("Result", succeeded ? "reprise-ok" : "reprise-echec")
            .ForContext("DurationMs", _clock.ElapsedMilliseconds);
        if (succeeded)
            log.Information("{Operation} : reprise {Attempt} réussie", _name, attempt);
        else
            log.Debug("{Operation} : reprise {Attempt} échouée", _name, attempt);
    }
}

/// <summary>
/// Échec attendu et récurrent (clé de registre refusée à chaque lancement…) : UNE ligne par session,
/// sans stack trace. Le type et le message de l'exception restent en champs.
/// </summary>
public static class OncePerSession
{
    private static readonly ConcurrentDictionary<string, byte> Seen = new();

    public static bool Log(
        ISerilogLogger log,
        string key,
        string code,
        string category,
        string template,
        Exception? cause = null,
        LogEventLevel level = LogEventLevel.Information)
    {
        if (!Seen.TryAdd(key, 0))
            return false;

        var tagged = log.Evt(code, category, "attendu");
        if (cause is not null)
            // ErrorType / ErrorMessage, jamais ExType / ExMessage (module 1.4.8) : ces deux-là sont les champs exType / exMsg
            // d'une exception jointe, et le tri du récap retiendrait la ligne comme « exception_traitee » (rule logs.md).
            tagged = tagged.ForContext("ErrorType", cause.GetType().FullName).ForContext("ErrorMessage", cause.Message);

        tagged.Write(level, template);
        return true;
    }
}

/// <summary>
/// Échecs d'API native. <c>GetLastError</c> n'a de sens que pour les API déclarées <c>SetLastError = true</c> :
/// pour les autres (ex. <c>SetForegroundWindow</c>) le code lu serait faux, on écrit une cause lisible.
/// Code en décimal ET en hexa (<c>Win32ErrorHex</c>, module 1.4.2, rétabli en 1.4.8) : un HRESULT ou un code DDC/CI
/// est négatif en décimal et ne se cherche qu'en hexa.
/// </summary>
public static class NativeCalls
{
    public static void LogFailure(
        ISerilogLogger log,
        string api,
        bool setsLastError,
        string? cause = null,
        LogEventLevel level = LogEventLevel.Warning)
    {
        var tagged = log.ForContext("Api", api);
        if (setsLastError)
        {
            var code = Marshal.GetLastPInvokeError();
            var message = new System.ComponentModel.Win32Exception(code).Message;
            var hex = "0x" + code.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
            tagged.ForContext("Win32Error", code)
                .ForContext("Win32ErrorHex", hex)
                .Write(level, "Échec de l'API {Api} : code Win32 {Win32Error} ({Win32ErrorHex}, {Win32Message})", api, code, hex, message);
        }
        else
        {
            tagged.ForContext("Cause", cause ?? "l'API n'indique pas de code d'erreur")
                .Write(level, "Échec de l'API {Api} : {Cause}", api, cause ?? "l'API n'indique pas de code d'erreur");
        }
    }
}
