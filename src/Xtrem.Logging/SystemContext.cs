using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Serilog;

namespace Xtrem.Logging;

/// <summary>
/// Contexte STATIQUE : une ligne au démarrage (Windows, .NET, CPU, RAM, GPU + pilote, écrans + DPI, disque libre).
/// Pas de chemin, pas de nom de machine. Le contexte dynamique est joint par les WARN/ERROR/FATAL.
/// </summary>
internal static class SystemContext
{
    private static int _warnedGpu;

    public static void LogAtStartup(ILogger log, string prefix, string dataRoot)
    {
        var displays = DisplaySummary.Describe();
        var gpu = TryDescribeGpu(log, prefix);
        log.ForContext("EventCode", $"{prefix}-SYS-001").ForContext("Category", "system").ForContext("Result", "ok")
            .Information(
                "Système : {Os}, process {ProcArch}, .NET {DotNet}, CPU {CpuCores} cœurs, RAM {RamMo} Mo, disque libre {DiskFreeMo} Mo, admin={IsAdmin}, locale={Locale}, écrans={Displays}, gpu={Gpu}",
                Environment.OSVersion.VersionString,
                RuntimeInformation.ProcessArchitecture.ToString(),
                Environment.Version.ToString(),
                Environment.ProcessorCount,
                GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024),
                DiskFreeMo(dataRoot),
                IsAdmin(),
                CultureInfo.CurrentUICulture.Name,
                displays,
                string.IsNullOrWhiteSpace(gpu) ? "aucun" : gpu);
    }

    public static long DiskFreeMo(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? -1 : new DriveInfo(root).AvailableFreeSpace / (1024 * 1024);
        }
        catch
        {
            return -1;
        }
    }

    private static string? TryDescribeGpu(ILogger log, string prefix)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            using var results = searcher.Get();
            var parts = new List<string>();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    var name = obj["Name"]?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    var driver = obj["DriverVersion"]?.ToString()?.Trim();
                    parts.Add(string.IsNullOrWhiteSpace(driver) ? name : name + " " + driver);
                }
            }

            return parts.Count == 0 ? null : string.Join("; ", parts);
        }
        catch (Exception ex)
        {
            // Une seule alerte par session, sans stack : l'échec WMI est un cas attendu sur certains PC.
            if (Interlocked.Exchange(ref _warnedGpu, 1) == 0)
            {
                log.ForContext("EventCode", $"{prefix}-SYS-GPU").ForContext("Category", "system")
                    .ForContext("Result", "indisponible").ForContext("ErrorType", ex.GetType().FullName)
                    .Information("GPU indisponible : {Reason}", ex.Message);
            }

            return null;
        }
    }

    private static bool IsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Nombre, taille et échelle des écrans, via Win32 (aucune dépendance WinUI).</summary>
internal static class DisplaySummary
{
    public static string Describe()
    {
        try
        {
            var parts = new List<string>();
            MonitorEnumProc callback = (IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                var primary = GetMonitorInfo(monitor, ref info) && (info.dwFlags & 1) != 0;
                var scale = GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX != 0
                    ? (int)Math.Round(dpiX * 100.0 / 96.0)
                    : (int?)null;
                var size = $"{rect.Right - rect.Left}x{rect.Bottom - rect.Top}" + (scale is null ? "" : $"@{scale}%");
                parts.Add(primary ? size + " principal" : size);
                return true;
            };

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            return parts.Count == 0 ? "aucun" : parts.Count + " " + string.Join(", ", parts);
        }
        catch
        {
            return "indisponible";
        }
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
