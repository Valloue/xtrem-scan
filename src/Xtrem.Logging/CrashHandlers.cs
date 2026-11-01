using Serilog;
using Serilog.Events;

namespace Xtrem.Logging;

/// <summary>
/// Intercepteurs de crash. <c>FATAL</c> seulement si le process va se terminer.
/// <see cref="Install"/> ne fait que vider le journal à la sortie : effacer le marqueur ici ferait passer un crash pour un arrêt propre.
/// </summary>
public static class CrashHandlers
{
    /// <summary>Fenêtre déjà fermée (HRESULT documenté 0x800710DD) : l'app continue.</summary>
    public const int ClosedWindowHResult = unchecked((int)0x800710DD);

    public static void Install(LoggingHost host)
    {
        var log = host.Logger;
        var prefix = host.EventPrefix;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => OnDomainUnhandled(host, args);
        TaskScheduler.UnobservedTaskException += (_, args) => OnUnobserved(log, prefix, args);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => host.Flush();
    }

    /// <summary>
    /// À appeler depuis <c>Application.UnhandledException</c> (WinUI), <c>async void</c> ou un timer.
    /// <paramref name="appContinues"/> = true → ERROR (Handled=true, l'app continue) ; false → FATAL + drapeau de crash.
    /// </summary>
    public static LogEventLevel HandleUiException(LoggingHost host, Exception exception, bool appContinues)
    {
        var tagged = host.Logger.ForContext("EventCode", $"{host.EventPrefix}-CRASH-UI").ForContext("Category", "crash");
        try
        {
            if (appContinues || IsClosedWindow(exception))
            {
                tagged.ForContext("Result", "continue")
                    .Error(exception, "Exception UI interceptée, l'app continue (Handled={Handled})", true);
                return LogEventLevel.Error;
            }

            host.Session.MarkCrash(exception);
            tagged.ForContext("Result", "fatal").Fatal(exception, "Exception non gérée (UI), le process va s'arrêter");
            host.Flush();
            // Dernière passe d'envoi bornée (module 1.4.0) : le crash part tout de suite, pas au lancement suivant.
            host.Telemetry.Dispose();
            return LogEventLevel.Fatal;
        }
        catch
        {
            return LogEventLevel.Fatal;
        }
    }

    public static bool IsClosedWindow(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.HResult == ClosedWindowHResult)
                return true;
        }

        return false;
    }

    private static void OnDomainUnhandled(LoggingHost host, UnhandledExceptionEventArgs args)
    {
        try
        {
            var exception = args.ExceptionObject as Exception
                ?? new Exception(args.ExceptionObject?.ToString() ?? "exception inconnue");

            // Seul un crash qui termine le process est FATAL.
            if (args.IsTerminating)
                host.Session.MarkCrash(exception);

            var tagged = host.Logger.ForContext("EventCode", $"{host.EventPrefix}-CRASH-DOMAIN")
                .ForContext("Category", "crash")
                .ForContext("Result", args.IsTerminating ? "fatal" : "continue");
            if (args.IsTerminating)
                tagged.Fatal(exception, "Exception domaine non gérée, le process va s'arrêter");
            else
                tagged.Error(exception, "Exception domaine non gérée, le process continue");

            host.Flush();
            if (args.IsTerminating)
                host.Telemetry.Dispose(); // dernière passe bornée : le crash part avant la fin du process
        }
        catch
        {
            // Filet anti-boucle.
        }
    }

    private static void OnUnobserved(Serilog.ILogger log, string prefix, UnobservedTaskExceptionEventArgs args)
    {
        try
        {
            log.ForContext("EventCode", $"{prefix}-CRASH-TASK").ForContext("Category", "crash")
                .ForContext("Result", "observe")
                .Error(args.Exception, "Tâche non observée ({Count} exception(s))", args.Exception.InnerExceptions.Count);
            args.SetObserved();
        }
        catch
        {
            // Filet anti-boucle.
        }
    }
}
