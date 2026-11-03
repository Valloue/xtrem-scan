namespace XtremScan.Services;

/// <summary>
/// Activité qu'une installation de mise à jour ne doit pas interrompre (enregistrement, export, écriture…).
/// Tant que <see cref="IsBusy"/> est vrai, <c>IUpdateService.InstallAndRestartAsync</c> refuse d'installer.
/// </summary>
public interface ICriticalActivity
{
    bool IsBusy { get; }

    /// <summary>Libellé court sans donnée personnelle (journalisé), ex. « export en cours ».</summary>
    string? BusyReason { get; }
}

/// <summary>Implémentation par défaut : rien de critique. L'app la remplace dans la DI quand elle a une activité critique.</summary>
public sealed class NoCriticalActivity : ICriticalActivity
{
    public bool IsBusy => false;

    public string? BusyReason => null;
}
