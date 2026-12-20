namespace XtremScan.Services;

/// <summary>
/// Le port Brother n'a pas rendu de réponse utilisable dans le délai. Ce n'est pas une annulation : l'appelant peut passer
/// par WIA si la résolution demandée y existe, sinon il prévient l'utilisateur.
/// </summary>
public sealed class ScannerSilentException : InvalidOperationException
{
    /// <summary>Connexion acceptée, mais aucune réponse aux commandes (canal bloqué).</summary>
    public const string Silent = "muet";

    /// <summary>Le scanner refuse la session (<c>-NG 401</c>) ou annonce qu'il n'est pas prêt pendant tout le délai.</summary>
    public const string Busy = "occupe";

    /// <summary>Aucune connexion possible : appareil éteint, hors du réseau, ou sans ce port.</summary>
    public const string Unreachable = "injoignable";

    /// <summary>Connexion perdue pendant l'échange.</summary>
    public const string Interrupted = "interrompu";

    public ScannerSilentException(string cause, long waitedMs, string message, Exception? inner = null)
        : base(message, inner)
    {
        Cause = cause;
        WaitedMs = waitedMs;
    }

    /// <summary>Cause stable, journalisée telle quelle.</summary>
    public string Cause { get; }

    /// <summary>Temps passé à attendre le scanner, en millisecondes.</summary>
    public long WaitedMs { get; }
}
