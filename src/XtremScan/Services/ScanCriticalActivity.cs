namespace XtremScan.Services;

/// <summary>
/// Activités de Xtrem Scan qu'une installation de mise à jour ne doit pas interrompre (Q13, D-UPDATE) : une acquisition
/// (aperçu, scan, page du PDF, export PNG / TIFF), l'enregistrement du PDF, la reconnaissance du texte. Tant que l'une
/// tourne, <c>UpdateService.InstallAndRestartAsync</c> refuse d'installer et le bandeau invite à réessayer.
/// <para>
/// Usage : <c>using var critical = activity.Begin("acquisition en cours");</c> autour de l'opération. Compteur sûr entre
/// threads ; un <see cref="IDisposable"/> rendu deux fois ne termine qu'une fois. Les libellés sont fixes, sans donnée
/// personnelle (ils sont journalisés par <c>UpdateService</c> en cas de refus).
/// </para>
/// </summary>
public sealed class ScanCriticalActivity : ICriticalActivity
{
    private readonly object _gate = new();
    private readonly List<string> _running = [];

    public bool IsBusy
    {
        get
        {
            lock (_gate)
                return _running.Count > 0;
        }
    }

    public string? BusyReason
    {
        get
        {
            lock (_gate)
                return _running.Count == 0 ? null : string.Join(", ", _running.Distinct());
        }
    }

    /// <summary>Début d'une activité critique ; la fin est le <see cref="IDisposable.Dispose"/> du résultat.</summary>
    public IDisposable Begin(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gate)
            _running.Add(reason);
        return new Scope(this, reason);
    }

    private void End(string reason)
    {
        lock (_gate)
            _running.Remove(reason);
    }

    private sealed class Scope(ScanCriticalActivity owner, string reason) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
                owner.End(reason);
        }
    }
}
