using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Text.Json;
using Serilog;

namespace Xtrem.Logging;

/// <summary>
/// Marqueur de session JSON : un fichier <c>session-{sid}.json</c> par lancement dans le dossier des logs.
/// Il contient sid, pid, début, version+commit, dernière activité, raison d'arrêt (quand elle est connue) et drapeau de crash.
/// Un arrêt propre le supprime. Au lancement suivant, chaque marqueur resté dont le process n'existe plus
/// est une session morte anormalement ; son type est déduit (voir <see cref="Classify"/>).
/// Une seconde instance vivante n'est jamais prise pour une session morte.
/// </summary>
public sealed class SessionTracker : IDisposable
{
    public const string TypeCrashIntercepted = "crash-intercepte";
    public const string TypeWindowsSessionEnd = "fin-session-windows";
    public const string TypeCrashUnintercepted = "crash-non-intercepte";
    public const string TypeRebooted = "pc-redemarre";
    public const string TypeKilled = "process-tue";

    public const string WindowsSessionEndReason = "windows-session-end";
    private const string MarkerPrefix = "session-";
    private const int MarkerFormat = 1;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TouchMinGap = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly ILogger _log;
    private readonly string _logDirectory;
    private readonly string _prefix;
    private readonly string _exeName;
    private readonly string _dataRoot;
    private readonly Stopwatch _uptime;
    private readonly object _gate = new();
    private SessionMarker _marker;
    private Timer? _heartbeat;
    private bool _opened;
    private bool _closed;
    private long _lastWriteTicks = Environment.TickCount64;

    internal SessionTracker(
        ILogger log,
        string logDirectory,
        string dataRoot,
        string eventPrefix,
        string exeName,
        BuildInfo build,
        string sessionId,
        Stopwatch uptime)
    {
        _log = log;
        _logDirectory = logDirectory;
        _dataRoot = dataRoot;
        _prefix = eventPrefix;
        _exeName = exeName;
        _uptime = uptime;
        SessionId = sessionId;

        using var self = Process.GetCurrentProcess();
        _marker = new SessionMarker
        {
            Fmt = MarkerFormat,
            Sid = sessionId,
            Pid = Environment.ProcessId,
            ProcStartUtc = SafeStartTime(self),
            StartUtc = DateTime.UtcNow,
            LastSeenUtc = DateTime.UtcNow,
            Version = build.Version,
            Commit = build.Commit
        };
    }

    public string SessionId { get; }

    public bool IsOpen => _opened && !_closed;

    /// <summary>Détecte les sessions mortes, pose le marqueur, écrit la ligne de démarrage et le contexte système.</summary>
    public void Open()
    {
        try
        {
            DetectPreviousSessions();
        }
        catch (Exception ex)
        {
            _log.ForContext("EventCode", $"{_prefix}-LIFE-004").ForContext("Category", "cycle")
                .ForContext("Result", "degrade").ForContext("ErrorType", ex.GetType().FullName)
                .Warning("Détection des sessions précédentes impossible : {Reason}", ex.Message);
        }

        try
        {
            Directory.CreateDirectory(_logDirectory);
            WriteMarker();
            _opened = true;
            _heartbeat = new Timer(_ => Heartbeat(), null, HeartbeatInterval, HeartbeatInterval);
        }
        catch (Exception ex)
        {
            _log.ForContext("EventCode", $"{_prefix}-LIFE-004").ForContext("Category", "cycle")
                .ForContext("Result", "degrade")
                .Warning(ex, "Marqueur de session indisponible — détection d'arrêt anormal désactivée");
        }

        _log.ForContext("EventCode", $"{_prefix}-LIFE-001").ForContext("Category", "cycle").ForContext("Result", "ok")
            .Information(
                "Session ouverte (module de journal {LogModule}, format {LogFormat})",
                XtremLog.ModuleVersion,
                XtremLog.FormatVersion);

        SystemContext.LogAtStartup(_log, _prefix, _dataRoot);
    }

    /// <summary>
    /// Appelé à chaque ligne de journal : la dernière activité connue suit le journal réel.
    /// L'écriture du marqueur est limitée à une toutes les 2 s (le battement de 5 s complète).
    /// </summary>
    internal void Touch()
    {
        if (!_opened || _closed || Environment.TickCount64 - Interlocked.Read(ref _lastWriteTicks) < (long)TouchMinGap.TotalMilliseconds)
            return;

        if (!Monitor.TryEnter(_gate))
            return;

        try
        {
            if (_closed)
                return;

            _marker.LastSeenUtc = DateTime.UtcNow;
            TryWriteMarker();
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>Un crash qui va terminer le process : le marqueur reste, avec son drapeau.</summary>
    public void MarkCrash(Exception? exception = null)
    {
        lock (_gate)
        {
            _marker.Crash = true;
            _marker.CrashType = exception?.GetType().FullName;
            TryWriteMarker();
        }
    }

    /// <summary>
    /// À appeler dès que Windows annonce la fin de session (WM_ENDSESSION, voir <see cref="HostShutdownHook"/>).
    /// Le process peut être tué juste après : on l'écrit tout de suite dans le marqueur.
    /// </summary>
    public void NoteWindowsSessionEnding()
    {
        lock (_gate)
        {
            _marker.StopReason = WindowsSessionEndReason;
            TryWriteMarker();
        }

        _log.ForContext("EventCode", $"{_prefix}-LIFE-005").ForContext("Category", "cycle")
            .ForContext("Result", "fin-session")
            .Information("Windows annonce la fin de session");
    }

    /// <summary>Arrêt propre : ligne de fin avec sa raison, puis le marqueur est supprimé.</summary>
    public void Close(string reason, int exitCode = 0)
    {
        lock (_gate)
        {
            if (_closed)
                return;

            _closed = true;
        }

        _log.ForContext("EventCode", $"{_prefix}-LIFE-002").ForContext("Category", "cycle").ForContext("Result", "ferme")
            .ForContext("DurationMs", _uptime.ElapsedMilliseconds)
            .Information("Session fermée. Raison : {ShutdownReason}, code {ExitCode}", reason, exitCode);

        Dispose();
        if (_opened)
            TryDelete(MarkerPath(SessionId));
    }

    public void Dispose()
    {
        _heartbeat?.Dispose();
        _heartbeat = null;
    }

    // ---------- détection des sessions mortes ----------

    private void DetectPreviousSessions()
    {
        if (!Directory.Exists(_logDirectory))
            return;

        foreach (var file in Directory.EnumerateFiles(_logDirectory, MarkerPrefix + "*.json"))
        {
            SessionMarker? previous;
            try
            {
                previous = JsonSerializer.Deserialize<SessionMarker>(File.ReadAllText(file), Json);
            }
            catch
            {
                previous = null;
            }

            if (previous is null || previous.Sid == SessionId)
            {
                if (previous is null)
                    TryDelete(file);
                continue;
            }

            if (IsStillRunning(previous))
                continue;

            var type = Classify(previous, _exeName, DateTime.UtcNow);
            _log.ForContext("EventCode", $"{_prefix}-LIFE-003").ForContext("Category", "crash")
                .ForContext("Result", "arret-anormal")
                .ForContext("PrevSid", previous.Sid)
                .ForContext("PrevStart", previous.StartUtc)
                .ForContext("PrevLastSeen", previous.LastSeenUtc)
                .ForContext("PrevVersion", previous.Version + (previous.Commit.Length > 0 ? "+" + previous.Commit : ""))
                .ForContext("AbnormalExitType", type)
                .Warning(
                    "Arrêt anormal de la session précédente : {AbnormalExitLabel}",
                    Label(type));
            TryDelete(file);
        }
    }

    /// <summary>
    /// Ordre : crash intercepté → fin de session Windows notifiée → crash non intercepté (journal Windows
    /// « Application Error » / « .NET Runtime » de cet exe) → PC redémarré après la dernière activité → process tué.
    /// </summary>
    internal static string Classify(SessionMarker previous, string exeName, DateTime nowUtc)
    {
        if (previous.Crash)
            return TypeCrashIntercepted;

        if (previous.StopReason == WindowsSessionEndReason)
            return TypeWindowsSessionEnd;

        if (HasWindowsCrashEvent(exeName, previous.StartUtc, previous.LastSeenUtc + TimeSpan.FromMinutes(2)))
            return TypeCrashUnintercepted;

        var bootUtc = nowUtc - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (bootUtc > previous.LastSeenUtc + TimeSpan.FromSeconds(5))
            return TypeRebooted;

        return TypeKilled;
    }

    internal static string Label(string type) => type switch
    {
        TypeCrashIntercepted => "crash intercepté",
        TypeWindowsSessionEnd => "fin de session Windows notifiée",
        TypeCrashUnintercepted => "crash non intercepté (signalé dans le journal Windows)",
        TypeRebooted => "PC redémarré après la dernière activité",
        _ => "process tué (aucun arrêt propre ni trace de crash)"
    };

    private static bool HasWindowsCrashEvent(string exeName, DateTime fromUtc, DateTime toUtc)
    {
        try
        {
            var query = "*[System[(EventID=1000 or EventID=1025 or EventID=1026) and TimeCreated[@SystemTime>='"
                + fromUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture)
                + "' and @SystemTime<='"
                + toUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture)
                + "']]]";
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query));
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    var text = SafeDescription(record);
                    if (text.Contains(exeName, StringComparison.OrdinalIgnoreCase))
                        return true;

                    foreach (var property in record.Properties)
                    {
                        if (property.Value?.ToString()?.Contains(exeName, StringComparison.OrdinalIgnoreCase) == true)
                            return true;
                    }
                }
            }
        }
        catch
        {
            // Journal Windows illisible (droits, service) : on retombe sur les autres indices.
        }

        return false;
    }

    private static string SafeDescription(EventRecord record)
    {
        try
        {
            return record.FormatDescription() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static bool IsStillRunning(SessionMarker marker)
    {
        try
        {
            using var process = Process.GetProcessById(marker.Pid);
            return Math.Abs((SafeStartTime(process) - marker.ProcStartUtc).TotalSeconds) < 2;
        }
        catch
        {
            return false;
        }
    }

    private static DateTime SafeStartTime(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    // ---------- fichier marqueur ----------

    private string MarkerPath(string sid) => Path.Combine(_logDirectory, MarkerPrefix + sid + ".json");

    private void Heartbeat()
    {
        lock (_gate)
        {
            if (_closed)
                return;

            _marker.LastSeenUtc = DateTime.UtcNow;
            TryWriteMarker();
        }
    }

    private void WriteMarker()
    {
        lock (_gate)
        {
            var path = MarkerPath(SessionId);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_marker, Json));
            File.Move(temp, path, overwrite: true);
            Interlocked.Exchange(ref _lastWriteTicks, Environment.TickCount64);
        }
    }

    private void TryWriteMarker()
    {
        try
        {
            WriteMarker();
        }
        catch
        {
            // Le marqueur manquant sera lu comme un process tué, jamais comme une boucle de log.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Relu au lancement suivant.
        }
    }

    internal sealed class SessionMarker
    {
        public int Fmt { get; set; }

        public string Sid { get; set; } = "";

        public int Pid { get; set; }

        public DateTime ProcStartUtc { get; set; }

        public DateTime StartUtc { get; set; }

        public DateTime LastSeenUtc { get; set; }

        public string Version { get; set; } = "";

        public string Commit { get; set; } = "";

        public string? StopReason { get; set; }

        public bool Crash { get; set; }

        public string? CrashType { get; set; }
    }
}
