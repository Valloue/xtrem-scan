using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Xtrem.Logging;

/// <summary>
/// Dernier maillon avant les fichiers : enregistre le fil d'Ariane, applique l'anti-rafale,
/// puis transmet au logger interne qui écrit le texte et le CLEF.
/// Anti-rafale : une même erreur (niveau + type + point de code + modèle) au-delà de la 3ᵉ fois en 60 s
/// n'est plus écrite ; une ligne récapitulative la remplace quand la fenêtre se ferme.
/// </summary>
internal sealed class PipelineSink : ILogEventSink, IDisposable
{
    public const int FullLinesPerWindow = 3;
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly Logger _files;
    private readonly BreadcrumbTrail _trail;
    private readonly string _prefix;
    private readonly Dictionary<string, BurstState> _bursts = new();
    private readonly object _gate = new();
    private readonly Timer _timer;
    private Func<ILogger>? _main;

    public PipelineSink(Logger files, BreadcrumbTrail trail, string eventPrefix)
    {
        _files = files;
        _trail = trail;
        _prefix = eventPrefix;
        _timer = new Timer(_ => FlushExpired(force: false), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>Le récapitulatif passe par le logger principal pour recevoir les enrichers (app, version, session…).</summary>
    public void Attach(Func<ILogger> main) => _main = main;

    /// <summary>Appelé à chaque événement : met à jour la dernière activité connue de la session.</summary>
    public Action? OnActivity { get; set; }

    public void Emit(LogEvent logEvent)
    {
        _trail.Record(logEvent);
        try
        {
            OnActivity?.Invoke();
        }
        catch
        {
            // Le suivi de session ne doit jamais bloquer une ligne de log.
        }

        if (!IsBurstCandidate(logEvent))
        {
            _files.Write(logEvent);
            return;
        }

        var key = BurstKey(logEvent);
        var forward = true;
        List<(string Template, int Occurrences, int Suppressed, string Level)>? recaps = null;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_bursts.TryGetValue(key, out var state) && now - state.WindowStart <= Window)
            {
                state.Count++;
                if (state.Count > FullLinesPerWindow)
                {
                    state.Suppressed++;
                    forward = false;
                }
            }
            else
            {
                if (state is { Suppressed: > 0 })
                    (recaps ??= new()).Add((state.Template, state.Count, state.Suppressed, state.Level));

                _bursts[key] = new BurstState(now, logEvent.MessageTemplate.Text, logEvent.Level.ToString())
                {
                    Count = 1
                };
            }
        }

        if (forward)
            _files.Write(logEvent);

        WriteRecaps(recaps);
    }

    /// <summary>À la fermeture : écrit les récapitulatifs encore en attente.</summary>
    public void FlushBursts() => FlushExpired(force: true);

    public void Dispose()
    {
        _timer.Dispose();
        _files.Dispose();
    }

    private void FlushExpired(bool force)
    {
        List<(string Template, int Occurrences, int Suppressed, string Level)>? recaps = null;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (key, state) in _bursts.ToArray())
            {
                if (!force && now - state.WindowStart <= Window)
                    continue;

                if (state.Suppressed > 0)
                    (recaps ??= new()).Add((state.Template, state.Count, state.Suppressed, state.Level));

                _bursts.Remove(key);
            }
        }

        WriteRecaps(recaps);
    }

    private void WriteRecaps(List<(string Template, int Occurrences, int Suppressed, string Level)>? recaps)
    {
        if (recaps is null || _main is null)
            return;

        foreach (var recap in recaps)
        {
            try
            {
                _main().ForContext("Burst", true)
                    .ForContext("EventCode", $"{_prefix}-LOG-BURST")
                    .ForContext("Category", "log")
                    .ForContext("Result", "recap")
                    .Warning(
                        "Erreur répétée {Occurrences} fois en 60 s ({Suppressed} lignes non écrites) : {RepeatedTemplate}",
                        recap.Occurrences,
                        recap.Suppressed,
                        recap.Template);
            }
            catch
            {
                // Le journal ne doit jamais faire tomber l'app.
            }
        }
    }

    private static bool IsBurstCandidate(LogEvent logEvent) =>
        !logEvent.Properties.ContainsKey("Burst")
        && (logEvent.Level >= LogEventLevel.Warning || logEvent.Exception is not null);

    private static string BurstKey(LogEvent logEvent)
    {
        var type = logEvent.Properties.TryGetValue("ExType", out var t) ? t.ToString() : "";
        var at = logEvent.Properties.TryGetValue("At", out var a) ? a.ToString() : "";
        return $"{logEvent.Level}|{type}|{at}|{logEvent.MessageTemplate.Text}";
    }

    private sealed class BurstState
    {
        public BurstState(DateTimeOffset windowStart, string template, string level)
        {
            WindowStart = windowStart;
            Template = template;
            Level = level;
        }

        public DateTimeOffset WindowStart { get; }

        public string Template { get; }

        public string Level { get; }

        public int Count { get; set; }

        public int Suppressed { get; set; }
    }
}
