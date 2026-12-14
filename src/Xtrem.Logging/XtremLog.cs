using System.Diagnostics;
using System.Runtime.CompilerServices;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using Serilog.Templates;

namespace Xtrem.Logging;

/// <summary>Point d'entrée du module de journalisation commun de la suite Xtrem.</summary>
public static class XtremLog
{
    /// <summary>Numéro du module (écrit sur la ligne de démarrage). Garder égal à <c>&lt;Version&gt;</c> du csproj.</summary>
    public const string ModuleVersion = "1.4.9";

    /// <summary>Version du schéma du .clef. À incrémenter si un champ change de nom ou de sens.</summary>
    public const string FormatVersion = "2";

    /// <summary>Variable d'environnement pour activer un niveau plus bas sans recompiler (ex. <c>Debug</c>).</summary>
    public const string LevelEnvironmentVariable = "XTREM_LOG_LEVEL";

    private const string TextTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext:l}: {Message:lj} {Properties:j}{NewLine}{Exception}";

    private const string ClefTemplate =
        "{ {" +
        "t: @t, lvl: @l, msg: @m, ex: @x, " +
        "exType: ExType, exMsg: ExMessage, hResult: HResult, hResultHex: HResultHex, at: At, inner: InnerChain, " +
        "src: SourceContext, evt: EventCode, cat: Category, result: Result, dur: DurationMs, corr: CorrelationId, " +
        "app: App, ver: Version, commit: Commit, dirty: BuildDirty, built: BuildDateUtc, chan: Channel, " +
        "sid: SessionId, iid: InstallId, pid: Pid, tid: ThreadId, osb: OsBuild, fmt: LogFormat, " +
        "trail: Trail, ctx: Ctx, " +
        "..rest()" +
        "} }\n";

    /// <summary>
    /// Crée le journal : fichiers, enrichissement, anti-rafale, scrub, suivi de session. Assigne aussi <c>Log.Logger</c>.
    /// Appeler ensuite <c>host.Session.Open()</c> puis <see cref="CrashHandlers.Install"/>.
    /// </summary>
    public static LoggingHost Initialize(XtremLogOptions options, [CallerFilePath] string callerFile = "")
    {
        // DllImport du module (comctl32, user32, shcore) : toujours depuis System32 (NativeLibraryPolicy).
        NativeLibraryPolicy.Install(typeof(XtremLog).Assembly);

        var root = LogPaths.Root(options.AppName);
        var logDirectory = Path.GetFullPath(options.LogDirectory ?? LogPaths.Logs(options.AppName));
        Directory.CreateDirectory(logDirectory);

        var build = BuildInfo.Read(options.Channel);
        var installId = InstallId.GetOrCreate(root);
        var sessionId = Guid.NewGuid().ToString("N");
        var uptime = Stopwatch.StartNew();
        var scrubber = new Scrubber(options.SourceRoot ?? GuessSourceRoot(callerFile));
        var exeName = options.ExeName ?? Process.GetCurrentProcess().ProcessName + ".exe";

        var levelSwitch = new LoggingLevelSwitch(ResolveLevel(options));

        var files = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.File(
                new ScrubbingTextFormatter(new MessageTemplateTextFormatter(TextTemplate), scrubber),
                Path.Combine(logDirectory, LogPaths.TextFilePattern),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: options.RetainedFiles,
                shared: true)
            .WriteTo.File(
                new ScrubbingTextFormatter(new ExpressionTemplate(ClefTemplate), scrubber, json: true),
                Path.Combine(logDirectory, LogPaths.ClefFilePattern),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: options.RetainedFiles,
                shared: true)
            .CreateLogger();

        var trail = new BreadcrumbTrail();
        var pipeline = new PipelineSink(files, trail, options.EventPrefix);

        var main = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(levelSwitch)
            .Enrich.FromLogContext()
            .Enrich.With(new ThreadIdEnricher())
            .Enrich.With(new ExceptionDetailEnricher(options.AppName))
            .Enrich.With(new FaultContextEnricher(trail, uptime))
            .Enrich.WithProperty("App", options.AppName)
            .Enrich.WithProperty("Version", build.Version)
            .Enrich.WithProperty("Commit", build.Commit)
            .Enrich.WithProperty("BuildDirty", build.Dirty)
            .Enrich.WithProperty("BuildDateUtc", build.BuiltUtc)
            .Enrich.WithProperty("Channel", build.Channel)
            .Enrich.WithProperty("SessionId", sessionId)
            .Enrich.WithProperty("InstallId", installId)
            .Enrich.WithProperty("Pid", Environment.ProcessId)
            .Enrich.WithProperty("OsBuild", Environment.OSVersion.Version.ToString())
            .Enrich.WithProperty("LogFormat", FormatVersion)
            .WriteTo.Sink(pipeline)
            .CreateLogger();

        pipeline.Attach(() => main);
        Log.Logger = main;

        var session = new SessionTracker(main, logDirectory, root, options.EventPrefix, exeName, build, sessionId, uptime);
        pipeline.OnActivity = session.Touch;
        var telemetry = new TelemetryUploader(options.Telemetry, options.AppName, build.Version, options.EventPrefix, logDirectory, main);
        var host = new LoggingHost(main, session, pipeline, levelSwitch, build, options, logDirectory, telemetry);

        main.ForContext("EventCode", $"{options.EventPrefix}-LOG-INIT").ForContext("Category", "log")
            .Debug(
                "Journal initialisé : module {LogModule}, niveau {MinimumLevel}, dossier des journaux créé",
                ModuleVersion,
                levelSwitch.MinimumLevel);
        return host;
    }

    private static LogEventLevel ResolveLevel(XtremLogOptions options)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(LevelEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment)
            && Enum.TryParse<LogEventLevel>(fromEnvironment.Trim(), ignoreCase: true, out var level))
        {
            return level;
        }

        // Journal détaillé toujours actif, quel que soit le canal (module 1.3.0) : pas de réglage utilisateur.
        return options.MinimumLevel ?? LogEventLevel.Debug;
    }

    /// <summary>Remonte du fichier appelant jusqu'au dossier qui contient un .sln (sinon un .git).</summary>
    private static string? GuessSourceRoot(string callerFile) => GuessSourceRoot(callerFile, IsSourceRoot);

    /// <summary>
    /// Racine des sources devinée depuis le fichier appelant, par <paramref name="isSourceRoot"/>. Module 1.4.9 :
    /// seulement pour un chemin avec lettre de lecteur (jamais le <c>/_/…</c> d'un build Release déterministe, qui
    /// remontait jusqu'à la racine du disque courant), et jamais à la racine d'un disque. Un autre compte Windows
    /// peut créer <c>C:\_\src\…</c> et <c>C:\.git</c> : la racine devenait <c>\</c>, vide après
    /// <c>TrimEnd</c>, et le scrub levait une exception à chaque ligne (journal et télémétrie coupés en silence ;
    /// audit de XtremSSH, A-13).
    /// </summary>
    internal static string? GuessSourceRoot(string callerFile, Func<string, bool> isSourceRoot)
    {
        try
        {
            if (!HasDriveLetter(callerFile))
                return null;

            for (var dir = Path.GetDirectoryName(callerFile); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                if (IsDriveRoot(dir))
                    break;
                if (isSourceRoot(dir))
                    return dir;
            }
        }
        catch
        {
            // Pas de racine déduite : les chemins absolus restent masqués par le scrub (<chemin>).
        }

        return null;
    }

    private static bool IsSourceRoot(string dir) =>
        Directory.EnumerateFiles(dir, "*.sln").Any() || Directory.Exists(Path.Combine(dir, ".git"));

    /// <summary>« X:\… » ou « X:/… » : chemin complet d'un disque local (ni <c>/_/</c>, ni UNC, ni relatif).</summary>
    private static bool HasDriveLetter(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private static bool IsDriveRoot(string dir) => dir.TrimEnd('\\', '/').Length <= 2;
}

/// <summary>Logger et suivi de session créés ensemble.</summary>
public sealed class LoggingHost : IDisposable
{
    private readonly PipelineSink _pipeline;
    private bool _disposed;

    internal LoggingHost(
        Logger logger,
        SessionTracker session,
        PipelineSink pipeline,
        LoggingLevelSwitch levelSwitch,
        BuildInfo build,
        XtremLogOptions options,
        string logDirectory,
        TelemetryUploader telemetry)
    {
        Logger = logger;
        Telemetry = telemetry;
        Session = session;
        LevelSwitch = levelSwitch;
        Build = build;
        EventPrefix = options.EventPrefix;
        AppName = options.AppName;
        LogDirectory = logDirectory;
        _pipeline = pipeline;
    }

    public Logger Logger { get; }

    public SessionTracker Session { get; }

    /// <summary>Permet de changer le niveau minimal à chaud (ex. depuis un réglage de l'app).</summary>
    public LoggingLevelSwitch LevelSwitch { get; }

    public BuildInfo Build { get; }

    public string EventPrefix { get; }

    public string AppName { get; }

    public string LogDirectory { get; }

    /// <summary>Envoi au serveur d'analyse : brancher <see cref="TelemetryUploader.IsEnabled"/> sur le réglage de l'app.</summary>
    public TelemetryUploader Telemetry { get; }

    /// <summary>Écrit les récapitulatifs en attente. N'arrête pas le journal.</summary>
    public void Flush()
    {
        try
        {
            _pipeline.FlushBursts();
        }
        catch
        {
            // Filet anti-boucle.
        }
    }

    /// <summary>Arrêt propre de l'app : ligne de fin avec sa raison, marqueur supprimé, fichiers vidés et fermés.</summary>
    public void Close(string reason, int exitCode = 0)
    {
        Session.Close(reason, exitCode);
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        // Récapitulatifs écrits avant la dernière passe d'envoi (Telemetry.Dispose), qui les emporte.
        Flush();
        Telemetry.Dispose();
        Session.Dispose();
        try
        {
            Logger.Dispose();
        }
        catch
        {
            // Déjà fermé.
        }
    }
}
