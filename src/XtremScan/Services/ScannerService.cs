using Microsoft.Extensions.Logging;
using Xtrem.Logging;
using XtremScan.Scanning;

namespace XtremScan.Services;

/// <summary>
/// WIA d'abord. Si le pilote plafonne et que le port Brother va plus haut, c'est ce port qui scanne.
/// <para>La liste des résolutions ne dépend pas de l'humeur du port Brother : une fois annoncée par l'appareil, elle est
/// gardée (<see cref="ScannerMemory"/>). Port muet : le pilote Windows fait le scan s'il accepte exactement la résolution
/// demandée, sinon l'utilisateur est prévenu. Jamais de résolution baissée en silence (D-SCAN-NATIVE).</para>
/// </summary>
public sealed class ScannerService : IScannerService
{
    private const int GrayDataType = 2;

    private readonly IScannerService _wia;
    private readonly BrotherScanClient _brother;
    private readonly Func<string, string?> _resolveAddress;
    private readonly ScannerMemory _memory;
    private readonly ILogger<ScannerService> _logger;
    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);

    // Scanners dont le port Brother est muet : une seule alerte au journal par panne, puis une ligne au retour.
    private readonly HashSet<string> _silent = new(StringComparer.Ordinal);
    private IReadOnlyList<ScannerDevice> _devices = [];

    public ScannerService(
        WiaScannerService wia,
        BrotherScanClient brother,
        ScannerAddressResolver addresses,
        ScannerMemory memory,
        ILogger<ScannerService> logger)
        : this(wia, brother, addresses.TryResolve, memory, logger)
    {
    }

    internal ScannerService(
        IScannerService wia,
        BrotherScanClient brother,
        Func<string, string?> resolveAddress,
        ScannerMemory memory,
        ILogger<ScannerService> logger)
    {
        _wia = wia;
        _brother = brother;
        _resolveAddress = resolveAddress;
        _memory = memory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ScannerDevice>> ListDevicesAsync()
    {
        _devices = await _wia.ListDevicesAsync();
        return _devices;
    }

    public async Task<IReadOnlyList<ScanSourceCapabilities>> ReadCapabilitiesAsync(string deviceId)
    {
        var name = NameOf(deviceId);
        var known = _memory.Find(deviceId, name);
        var host = ResolveHost(deviceId, name);
        var cause = host is null ? ScannerSilentException.Unreachable : null;
        var waitedMs = 0L;
        BrotherProfile? profile = null;
        if (host is not null)
        {
            try
            {
                profile = await _brother.ProbeAsync(host);
            }
            catch (ScannerSilentException exception)
            {
                cause = exception.Cause;
                waitedMs = exception.WaitedMs;
            }
            catch (Exception exception)
            {
                // Réponse reçue mais inattendue : cas non prévu, l'exception est jointe. ID WIA seulement, jamais l'IP (Q-1).
                cause = "reponse-inattendue";
                _logger.LogEvt(LogLevel.Warning, exception, LogEvents.BrotherProbe, LogCategories.Scan, "echec",
                    "Le port Brother de {Device} a donné une réponse inattendue", deviceId);
            }
        }

        var wia = await _wia.ReadCapabilitiesAsync(deviceId);
        var wiaX = wia.Count == 0 ? 0 : wia.Max(source => source.Horizontal.Maximum);
        var wiaY = wia.Count == 0 ? 0 : wia.Max(source => source.Vertical.Maximum);

        if (profile is not null)
        {
            ReportBack(deviceId);
            if (!ScanRouting.GoesHigher(profile, wia))
            {
                _routes.Remove(deviceId);
                return ForWindows(wia, null);
            }

            _memory.Remember(deviceId, name, profile);
            _routes[deviceId] = new Route(host, wia, wiaX, wiaY);
            _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherProbe, LogCategories.Scan, "brother",
                "Scanner {Device} : WIA {WiaX}x{WiaY} dpi, port Brother {MaxX}x{MaxY} dpi",
                deviceId,
                wiaX,
                wiaY,
                profile.MaxX,
                profile.MaxY);
            return [profile.ToSource()];
        }

        if (known is not null && ScanRouting.GoesHigher(known, wia))
        {
            var kept = new ScanOutage(true, wiaX, wiaY, cause);
            _routes[deviceId] = new Route(host, wia, wiaX, wiaY) { Outage = kept };
            ReportSilent(deviceId, kept, waitedMs, "resolutions");
            return [known.ToSource(kept)];
        }

        _routes.Remove(deviceId);
        if (cause == ScannerSilentException.Unreachable)
        {
            // Rien n'écoute sur ce port et il n'a jamais répondu : scanner d'une autre marque ou USB, WIA est sa voie normale.
            _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherProbe, LogCategories.Scan, "absent",
                "Pas de port Brother pour {Device} : pilote Windows seul, {WiaX}x{WiaY} dpi", deviceId, wiaX, wiaY);
            return ForWindows(wia, null);
        }

        var outage = new ScanOutage(false, wiaX, wiaY, cause);
        ReportSilent(deviceId, outage, waitedMs, "resolutions");
        return ForWindows(wia, outage);
    }

    public async Task<ScanResult> ScanAsync(ScanRequest request)
    {
        if (!_routes.TryGetValue(request.DeviceId, out var route))
        {
            return await ScanWithWindowsAsync(request);
        }

        var windowsCanRun = ScanRouting.WiaCanRun(route.Windows, request.Source, request.DpiX, request.DpiY, request.ColorMode);
        if (route.Outage is not null && windowsCanRun)
        {
            // Port déjà connu muet : pas d'attente à chaque page. « Actualiser » le réinterroge.
            return await ReplaceBrotherAsync(request, route);
        }

        try
        {
            var host = route.Host ?? ResolveHost(request.DeviceId, NameOf(request.DeviceId))
                ?? throw new ScannerSilentException(ScannerSilentException.Unreachable, 0, "Adresse du scanner introuvable.");
            var result = await _brother.ScanAsync(host, request);
            route.Outage = null;
            ReportBack(request.DeviceId);
            return result;
        }
        catch (ScannerSilentException exception)
        {
            route.Outage = new ScanOutage(true, route.WindowsMaxX, route.WindowsMaxY, exception.Cause);
            ReportSilent(request.DeviceId, route.Outage, exception.WaitedMs, request.Preview ? "apercu" : "scan");
            if (windowsCanRun)
            {
                return await ReplaceBrotherAsync(request, route);
            }

            throw new ScannerSilentException(exception.Cause, exception.WaitedMs, route.Outage.RefusedMessage, exception);
        }
    }

    /// <summary>
    /// Le pilote Windows fait le scan à la place du port Brother, à la même résolution. La profondeur suit la couleur :
    /// celle choisie à l'écran vient de la liste Brother.
    /// </summary>
    private async Task<ScanResult> ReplaceBrotherAsync(ScanRequest request, Route route)
    {
        _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherScan, LogCategories.Scan, "repli-wia",
            "Port Brother muet : {DpiX}x{DpiY} dpi demandés au pilote Windows", request.DpiX, request.DpiY);
        request.Stage?.Report(ScanStage.Scanning);
        var result = await ScanWithWindowsAsync(request with { BitDepth = request.ColorMode == GrayDataType ? 8 : 24 });
        return result with { Outage = route.Outage };
    }

    private async Task<ScanResult> ScanWithWindowsAsync(ScanRequest request)
    {
        if (request.Preview || request.FormatId != ScanFormats.Pdf)
        {
            return await _wia.ScanAsync(request);
        }

        var scanned = await _wia.ScanAsync(request with { FormatId = ScanFormats.WiaJpeg });
        var pdfPath = Path.Combine(request.OutputDirectory, ScanFileNames.Build(false, ".pdf"));
        try
        {
            PdfJpegWriter.Write(scanned.FilePath, pdfPath, request.DpiX, request.DpiY);
        }
        catch (Exception exception)
        {
            TryDelete(pdfPath);
            _logger.LogEvt(LogLevel.Error, exception, LogEvents.Export, LogCategories.Scan, "echec",
                "Page PDF impossible à écrire depuis le JPEG WIA");
            throw;
        }

        Directory.CreateDirectory(AppPaths.Preview);
        var display = Path.Combine(AppPaths.Preview, Path.GetFileName(scanned.FilePath));
        File.Move(scanned.FilePath, display, overwrite: true);
        return scanned with { FilePath = pdfPath, DisplayPath = display };
    }

    /// <summary>Sources du pilote Windows, avec le PDF (écrit par l'app à partir d'un JPEG).</summary>
    private static IReadOnlyList<ScanSourceCapabilities> ForWindows(IReadOnlyList<ScanSourceCapabilities> sources, ScanOutage? outage)
    {
        return sources.Select(source => new ScanSourceCapabilities
        {
            Kind = source.Kind,
            Label = source.Label,
            Horizontal = source.Horizontal,
            Vertical = source.Vertical,
            OpticalX = source.OpticalX,
            OpticalY = source.OpticalY,
            GrayscaleHorizontal = source.GrayscaleHorizontal,
            GrayscaleVertical = source.GrayscaleVertical,
            ColorModes = source.ColorModes,
            BitDepths = source.BitDepths,
            Formats = source.Formats.Any(format => format.Id == ScanFormats.Pdf)
                ? source.Formats
                : [.. source.Formats, ScanFormats.PdfFormat],
            Outage = outage,
        }).ToList();
    }

    private void ReportSilent(string deviceId, ScanOutage outage, long waitedMs, string step)
    {
        // Cas géré : cause et durée en propriétés, exception non jointe (rule logs.md). ID WIA seulement, jamais l'IP (Q-1).
        _logger.LogEvt(_silent.Add(deviceId) ? LogLevel.Warning : LogLevel.Debug, LogEvents.BrotherProbe, LogCategories.Scan, "repli-wia",
            "Le port Brother de {Device} ne répond pas (cause {Cause}, étape {Step}) après {DurationMs} ms : liste gardée {ListKept}, pilote Windows jusqu'à {WiaX}x{WiaY} dpi",
            deviceId,
            outage.Cause ?? "inconnue",
            step,
            waitedMs,
            outage.ListKept,
            outage.WindowsMaxX,
            outage.WindowsMaxY);
    }

    private void ReportBack(string deviceId)
    {
        if (_silent.Remove(deviceId))
        {
            _logger.LogEvt(LogLevel.Information, LogEvents.BrotherProbe, LogCategories.Scan, "canal-revenu",
                "Le port Brother de {Device} répond de nouveau", deviceId);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Méthode statique : journal du module par AppLog, sans chemin. Le fichier reste ; la suite continue.
            AppLog.For(nameof(ScannerService)).Evt(LogEvents.Export, LogCategories.Scan, "fichier-garde")
                .Warning(exception, "Fichier partiel impossible à supprimer");
        }
    }

    private string? NameOf(string deviceId) => _devices.FirstOrDefault(device => device.Id == deviceId)?.Name;

    private string? ResolveHost(string deviceId, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.DeviceAddress, LogCategories.Scan, "sans-nom",
                "Adresse réseau de {Device} : nom WIA absent", deviceId);
            return null;
        }

        var host = _resolveAddress(name);
        // ID WIA seulement : ni l'IP (Q-1), ni le nom affiché (il peut porter l'adresse MAC).
        _logger.LogEvt(LogLevel.Debug, LogEvents.DeviceAddress, LogCategories.Scan, host is null ? "absente" : "trouvee",
            "Adresse réseau de {Device} : trouvée {Found}", deviceId, host is not null);
        return host;
    }

    /// <summary>Scanner dont la voie normale est le port Brother.</summary>
    private sealed class Route(string? host, IReadOnlyList<ScanSourceCapabilities> windows, int windowsMaxX, int windowsMaxY)
    {
        public string? Host { get; } = host;

        public IReadOnlyList<ScanSourceCapabilities> Windows { get; } = windows;

        public int WindowsMaxX { get; } = windowsMaxX;

        public int WindowsMaxY { get; } = windowsMaxY;

        /// <summary>Non null : le port n'a pas répondu à la dernière demande.</summary>
        public ScanOutage? Outage { get; set; }
    }
}
