using System.Diagnostics;
using Serilog.Core;
using Serilog.Events;

namespace Xtrem.Logging;

/// <summary>Ajoute le thread managé sur chaque ligne.</summary>
internal sealed class ThreadIdEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) =>
        logEvent.AddPropertyIfAbsent(
            propertyFactory.CreateProperty("ThreadId", Environment.CurrentManagedThreadId));
}

/// <summary>
/// Sort l'exception en champs : type, message, HRESULT (décimal et hexa), première frame du code de l'app
/// (fichier:ligne, jamais une frame du framework), types des exceptions internes.
/// </summary>
internal sealed class ExceptionDetailEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var exception = logEvent.Exception;
        if (exception is null)
            return;

        void Add(string name, object? value)
        {
            if (value is not null)
                logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty(name, value));
        }

        Add("ExType", exception.GetType().FullName);
        Add("ExMessage", exception.Message);
        Add("HResult", exception.HResult);
        Add("HResultHex", "0x" + exception.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
        Add("At", FirstAppFrame(exception));

        var inner = new List<string>();
        for (var e = exception.InnerException; e is not null; e = e.InnerException)
            inner.Add(e.GetType().FullName ?? e.GetType().Name);
        if (inner.Count > 0)
            Add("InnerChain", inner.ToArray());
    }

    private static readonly string[] FrameworkPrefixes =
        ["System", "Microsoft", "mscorlib", "netstandard", "Windows", "WinRT", "Serilog"];

    /// <summary>Première frame d'un assembly qui n'est pas le framework, en partant de l'exception la plus interne.</summary>
    internal static string? FirstAppFrame(Exception exception)
    {
        try
        {
            var chain = new List<Exception>();
            for (var e = exception; e is not null; e = e.InnerException)
                chain.Add(e);

            for (var i = chain.Count - 1; i >= 0; i--)
            {
                foreach (var frame in new StackTrace(chain[i], fNeedFileInfo: true).GetFrames())
                {
                    var method = frame.GetMethod();
                    var assembly = method?.DeclaringType?.Assembly.GetName().Name ?? "";
                    if (method is null || IsFramework(assembly))
                        continue;

                    if (frame.GetFileName() is { } file)
                        return $"{Path.GetFileName(file)}:{frame.GetFileLineNumber()}";

                    return $"{method.DeclaringType?.Name}.{method.Name}";
                }
            }

            return exception.TargetSite is { } site ? $"{site.DeclaringType?.Name}.{site.Name}" : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsFramework(string assemblyName)
    {
        foreach (var prefix in FrameworkPrefixes)
        {
            if (assemblyName.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}

/// <summary>
/// Sur WARN, ERROR et FATAL : fil d'Ariane (codes et modèles des dernières actions, sans valeurs)
/// et contexte dynamique du process (mémoire, durée de session, handles, threads).
/// Le contexte statique (Windows, CPU, GPU…) reste sur la ligne de démarrage.
/// </summary>
internal sealed class FaultContextEnricher : ILogEventEnricher
{
    private readonly BreadcrumbTrail _trail;
    private readonly Stopwatch _uptime;

    public FaultContextEnricher(BreadcrumbTrail trail, Stopwatch uptime)
    {
        _trail = trail;
        _uptime = uptime;
    }

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.Level < LogEventLevel.Warning)
            return;

        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("Trail", _trail.Snapshot()));
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("Ctx", DynamicContext(), destructureObjects: true));
    }

    private object DynamicContext()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return new
            {
                MemMb = process.WorkingSet64 / (1024 * 1024),
                ManagedMb = GC.GetTotalMemory(false) / (1024 * 1024),
                UptimeS = (long)_uptime.Elapsed.TotalSeconds,
                Handles = process.HandleCount,
                Threads = process.Threads.Count
            };
        }
        catch
        {
            return new { UptimeS = (long)_uptime.Elapsed.TotalSeconds };
        }
    }
}
