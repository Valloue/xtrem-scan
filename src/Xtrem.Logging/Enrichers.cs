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
/// (fichier:ligne, jamais une frame du framework ni d'une bibliothèque tierce), types des exceptions internes.
/// </summary>
internal sealed class ExceptionDetailEnricher : ILogEventEnricher
{
    // Assemblies du code de l'app : AppName (identique à l'assembly, XtremLogOptions) et l'exe lancé.
    private readonly string[] _appAssemblies;

    public ExceptionDetailEnricher(string appName)
    {
        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(appName))
            names.Add(appName);
        if (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name is { Length: > 0 } entry
            && !names.Contains(entry, StringComparer.Ordinal))
            names.Add(entry);
        _appAssemblies = names.ToArray();
    }

    /// <summary>Assemblies tenus pour le code de l'app (contrôle du harnais : AppName, puis l'exe lancé s'il diffère).</summary>
    internal IReadOnlyList<string> AppAssemblies => _appAssemblies;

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
        Add("At", FirstAppFrame(exception, _appAssemblies));

        var inner = new List<string>();
        for (var e = exception.InnerException; e is not null; e = e.InnerException)
            inner.Add(e.GetType().FullName ?? e.GetType().Name);
        if (inner.Count > 0)
            Add("InnerChain", inner.ToArray());
    }

    private static readonly string[] FrameworkPrefixes =
        ["System", "Microsoft", "mscorlib", "netstandard", "Windows", "WinRT", "Serilog"];

    /// <summary>
    /// Première frame du code de l'app (assembly <paramref name="appAssemblies"/>, ou <c>{nom}.*</c>), en partant de
    /// l'exception la plus interne : une frame d'une bibliothèque tierce (Tesseract, pilote…) ou du framework n'est
    /// jamais retenue. À défaut de frame de l'app (exception née et attrapée hors de l'app) : première frame hors
    /// framework, puis la méthode qui a levé l'exception.
    /// </summary>
    internal static string? FirstAppFrame(Exception exception, IReadOnlyList<string> appAssemblies)
    {
        try
        {
            var chain = new List<Exception>();
            for (var e = exception; e is not null; e = e.InnerException)
                chain.Add(e);

            var frames = new List<(StackFrame Frame, System.Reflection.MethodBase Method, string Assembly)>();
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                foreach (var frame in new StackTrace(chain[i], fNeedFileInfo: true).GetFrames())
                {
                    if (frame.GetMethod() is { } method)
                        frames.Add((frame, method, method.DeclaringType?.Assembly.GetName().Name ?? ""));
                }
            }

            foreach (var (frame, method, assembly) in frames)
            {
                if (IsApp(assembly, appAssemblies))
                    return Describe(frame, method);
            }

            foreach (var (frame, method, assembly) in frames)
            {
                if (!IsFramework(assembly))
                    return Describe(frame, method);
            }

            return exception.TargetSite is { } site ? $"{site.DeclaringType?.Name}.{site.Name}" : null;
        }
        catch
        {
            return null;
        }
    }

    private static string Describe(StackFrame frame, System.Reflection.MethodBase method) =>
        frame.GetFileName() is { } file
            ? $"{Path.GetFileName(file)}:{frame.GetFileLineNumber()}"
            : $"{method.DeclaringType?.Name}.{method.Name}";

    /// <summary>Assembly de l'app : nom identique, ou <c>{nom}.*</c> (jamais un simple préfixe sans point).</summary>
    internal static bool IsApp(string assemblyName, IReadOnlyList<string> appAssemblies)
    {
        foreach (var app in appAssemblies)
        {
            if (string.Equals(assemblyName, app, StringComparison.Ordinal)
                || assemblyName.StartsWith(app + ".", StringComparison.Ordinal))
                return true;
        }

        return false;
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
