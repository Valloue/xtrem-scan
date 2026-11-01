using System.Runtime.InteropServices;

namespace Xtrem.Logging;

/// <summary>
/// Reçoit <c>WM_ENDSESSION</c> sur une fenêtre de NIVEAU SUPÉRIEUR (la fenêtre principale de l'app).
/// Une fenêtre « message-only » ne reçoit pas ce message. Branchement :
/// <code>var hook = HostShutdownHook.TryAttach(hwnd, () =&gt; host.Session.NoteWindowsSessionEnding(), onCloseByInstaller);</code>
/// Un installeur qui ferme l'app (Restart Manager : Inno <c>CloseApplications</c>, mise à jour) envoie le même message
/// avec <c>ENDSESSION_CLOSEAPP</c> : ce n'est pas une fin de session Windows, <c>onCloseByInstaller</c> est appelé à la place.
/// </summary>
public sealed class HostShutdownHook : IDisposable
{
    public const uint WmEndSession = 0x0016;

    /// <summary>Bit de <c>lParam</c> : fermeture demandée par un installeur (Restart Manager), pas par Windows.</summary>
    public const long EndSessionCloseApp = 0x1;

    private const uint SubclassId = 41;

    // Accroches libérées hors du fil de la fenêtre : gardées en vie jusqu'à la fin du processus (voir Dispose).
    private static readonly List<HostShutdownHook> Detached = [];

    private readonly IntPtr _hwnd;
    private readonly Action _onShutdown;
    private readonly Action? _onCloseByInstaller;
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private SubclassProc? _proc;
    private bool _fired;
    private volatile bool _disposed;

    private HostShutdownHook(IntPtr hwnd, Action onShutdown, Action? onCloseByInstaller)
    {
        _hwnd = hwnd;
        _onShutdown = onShutdown;
        _onCloseByInstaller = onCloseByInstaller;
    }

    /// <summary><c>WM_ENDSESSION</c> avec <c>wParam != 0</c> : la session se termine réellement (ou l'installeur ferme l'app).</summary>
    public static bool IsWindowsShutdown(uint message, IntPtr wParam) =>
        message == WmEndSession && wParam != IntPtr.Zero;

    /// <summary>Fermeture par un installeur (Restart Manager) : <c>WM_ENDSESSION</c> réel avec <c>ENDSESSION_CLOSEAPP</c>.</summary>
    public static bool IsInstallerClose(uint message, IntPtr wParam, IntPtr lParam) =>
        IsWindowsShutdown(message, wParam) && (lParam.ToInt64() & EndSessionCloseApp) != 0;

    public static HostShutdownHook? TryAttach(IntPtr hwnd, Action onShutdown) => TryAttach(hwnd, onShutdown, null);

    /// <summary>
    /// <paramref name="onCloseByInstaller"/> : appelé à la place de <paramref name="onShutdown"/> quand un installeur
    /// ferme l'app (null = même traitement qu'une fin de session Windows). À appeler sur le fil de la fenêtre.
    /// </summary>
    public static HostShutdownHook? TryAttach(IntPtr hwnd, Action onShutdown, Action? onCloseByInstaller)
    {
        if (hwnd == IntPtr.Zero)
            return null;

        var hook = new HostShutdownHook(hwnd, onShutdown, onCloseByInstaller);
        hook._proc = hook.Subclass;
        return SetWindowSubclass(hwnd, hook._proc, SubclassId, IntPtr.Zero) ? hook : null;
    }

    /// <summary>
    /// Retire la sous-classe. Windows exige le fil de la fenêtre pour <c>RemoveWindowSubclass</c> : appelé d'un autre fil
    /// (arrêt parti d'un fil de fond), l'accroche est seulement désactivée et son délégué reste référencé jusqu'à la fin
    /// du processus, pour que la sous-classe encore posée n'appelle jamais un délégué libéré.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_proc is null || _hwnd == IntPtr.Zero)
            return;

        if (Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            lock (Detached)
                Detached.Add(this);
            return;
        }

        RemoveWindowSubclass(_hwnd, _proc, SubclassId);
        _proc = null;
    }

    private IntPtr Subclass(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (!_fired && !_disposed && IsWindowsShutdown(msg, wParam))
        {
            _fired = true;
            var callback = IsInstallerClose(msg, wParam, lParam) && _onCloseByInstaller is not null
                ? _onCloseByInstaller
                : _onShutdown;
            try
            {
                callback();
            }
            catch
            {
                // L'arrêt continue même si le journal échoue.
            }
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
}
