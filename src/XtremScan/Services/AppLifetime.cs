using Microsoft.Extensions.Logging;
using Xtrem.Logging;

namespace XtremScan.Services;

/// <summary>Arrêt propre de l'app, demandé par un service (ex. installation d'une mise à jour).</summary>
public interface IAppLifetime
{
    /// <summary>
    /// Sauve les réglages, arrête les services, ferme le journal (ligne LIFE-002 avec <paramref name="reason"/>),
    /// puis <c>Environment.Exit(<paramref name="exitCode"/>)</c>. Ne revient pas.
    /// Raisons usuelles : <c>utilisateur</c>, <c>windows</c>, <c>mise-a-jour</c>, <c>erreur</c>.
    /// </summary>
    void Shutdown(string reason, int exitCode = 0);

    /// <summary>Arrêt commencé (fermeture, mise à jour) : plus rien à lancer.</summary>
    bool IsStopping { get; }
}

/// <summary>
/// Implémentation sans WinUI. L'app y inscrit ses arrêts de services (<see cref="RegisterStop"/>) ;
/// <see cref="Stop"/> sert aussi à la fermeture normale de la fenêtre, où le process se termine tout seul.
/// Idempotent : un second appel ne fait rien.
/// </summary>
public sealed class AppLifetime : IAppLifetime
{
    private readonly ISettingsService _settings;
    private readonly LoggingHost _host;
    private readonly ILogger<AppLifetime> _logger;
    private readonly List<(string Name, Action Stop)> _stops = [];
    private int _stopped;

    public AppLifetime(ISettingsService settings, LoggingHost host, ILogger<AppLifetime> logger)
    {
        _settings = settings;
        _host = host;
        _logger = logger;
    }

    /// <summary>Vrai dès que l'arrêt a commencé.</summary>
    public bool IsStopping => Volatile.Read(ref _stopped) == 1;

    /// <summary>Inscrit un arrêt de service ; exécutés en ordre inverse d'inscription.</summary>
    public void RegisterStop(string name, Action stop)
    {
        lock (_stops)
            _stops.Add((name, stop));
    }

    public void Shutdown(string reason, int exitCode = 0)
    {
        Stop(reason, exitCode);
        Environment.Exit(exitCode);
    }

    /// <summary>Arrêt propre SANS quitter le process (la fenêtre principale vient de se fermer).</summary>
    public void Stop(string reason, int exitCode = 0)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
            return;

        // Arrêt de Windows : le process est terminé quelques millisecondes après LIFE-005, en plein arrêt des services
        // (constaté dans Xtrem Light, récap du 2026-10-30). Réglages sauvés et LIFE-002 écrits d'abord ; la fermeture
        // du journal plus bas n'écrit pas une seconde ligne LIFE-002 (session déjà fermée).
        if (reason == "windows")
        {
            _settings.Save();
            _host.Session.Close(reason, exitCode);
        }

        (string Name, Action Stop)[] stops;
        lock (_stops)
            stops = [.. _stops];

        for (var i = stops.Length - 1; i >= 0; i--)
        {
            try
            {
                stops[i].Stop();
            }
            catch (Exception ex)
            {
                _logger.LogEvt(LogLevel.Warning, ex, LogEvents.AppClose, LogCategories.App, "degrade",
                    "Arrêt du service {Service} en échec, fermeture poursuivie", stops[i].Name);
            }
        }

        _settings.Save();
        _host.Close(reason, exitCode);
    }
}
