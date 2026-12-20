using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Xtrem.Logging;
using XtremScan.Scanning;

namespace XtremScan.Services;

/// <summary>
/// Délais du port Brother. Mesurés le 2026-12-20 sur le DCP-J1050DW : après un scan, l'appareil refuse la session
/// (<c>-NG 401</c>) environ une seconde, puis l'accepte mais ne répond au bail que 11 s après la fin de la page.
/// </summary>
public sealed record BrotherTimings
{
    public TimeSpan Connect { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Lecture des résolutions : au-delà du retour normal après un scan (11 s), sans bloquer trop longtemps l'écran.</summary>
    public TimeSpan ProbeReady { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Avant une page : on laisse au scanner presque trois fois son retour normal.</summary>
    public TimeSpan ScanReady { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Silence maximal pendant la page, premier octet compris. Large exprès : à 1200 × 2400 dpi, l'appareil se tait environ
    /// une minute avant les premières données (mesuré le 2026-12-20).
    /// </summary>
    public TimeSpan PageIdle { get; init; } = TimeSpan.FromSeconds(180);

    public TimeSpan SessionEnd { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Acquisition JPEG via le port 54921. Le flux est écrit sur le disque, pas gardé en mémoire.
/// <para>Deux règles, sans lesquelles l'appareil se bloque (docs/files/BrotherScanClient.md) : une seule session à la fois,
/// lue jusqu'à sa clôture (<c>0x80</c>) ; et on attend la réponse au bail sur la même connexion, on ne coupe pas pour
/// recommencer.</para>
/// </summary>
public sealed class BrotherScanClient
{
    private const int MaxPageBytes = 768 * 1024 * 1024;
    private const byte PageEnd = 0x82;
    private const byte SessionClosed = 0x80;

    private readonly ILogger<BrotherScanClient> _logger;
    private readonly Func<string, CancellationToken, Task<Stream>> _connect;
    private readonly BrotherTimings _timings;

    // Le scanner n'accepte qu'une session : sonde et acquisition ne se croisent jamais.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private long _lastPageEnd;

    public BrotherScanClient(ILogger<BrotherScanClient> logger)
        : this(logger, null, new BrotherTimings())
    {
    }

    internal BrotherScanClient(
        ILogger<BrotherScanClient> logger,
        Func<string, CancellationToken, Task<Stream>>? connect,
        BrotherTimings timings)
    {
        _logger = logger;
        _timings = timings;
        _connect = connect ?? ConnectAsync;
    }

    /// <summary>Plafonds annoncés par l'appareil. <see cref="ScannerSilentException"/> s'il ne répond pas.</summary>
    public async Task<BrotherProfile> ProbeAsync(string host)
    {
        await _turn.WaitAsync();
        try
        {
            var clock = Stopwatch.StartNew();
            await using var stream = await OpenAsync(host, clock, _timings.ProbeReady, CancellationToken.None);
            var floor = await LeaseAsync(stream, BrotherScanProtocol.FloorProbeDpi, "GRAY64", clock, _timings.ProbeReady);
            var gray = await LeaseAsync(stream, BrotherScanProtocol.CeilingProbeDpi, "GRAY64", clock, _timings.ProbeReady);
            var color = await LeaseAsync(stream, BrotherScanProtocol.CeilingProbeDpi, "CGRAY", clock, _timings.ProbeReady);
            // Jamais l'adresse IP du scanner dans le journal (Q-1) : seulement ce que le bail annonce.
            _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherProbe, LogCategories.Scan, "ok",
                "Port Brother : gris {GrayX}x{GrayY} dpi, couleur {ColorX}x{ColorY} dpi, réponse en {DurationMs} ms",
                gray.DpiX,
                gray.DpiY,
                color.DpiX,
                color.DpiY,
                clock.ElapsedMilliseconds);
            return new BrotherProfile
            {
                MinX = floor.DpiX,
                MinY = floor.DpiY,
                MaxX = color.DpiX,
                MaxY = color.DpiY,
                GrayMaxX = gray.DpiX,
                GrayMaxY = gray.DpiY,
            };
        }
        finally
        {
            _turn.Release();
        }
    }

    public async Task<ScanResult> ScanAsync(string host, ScanRequest request)
    {
        var mode = BrotherScanProtocol.ColorMode(request.ColorMode);
        Directory.CreateDirectory(request.OutputDirectory);
        var path = Path.Combine(request.OutputDirectory, ScanFileNames.Build(request.Preview, ".jpg"));
        using var overall = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        await _turn.WaitAsync(overall.Token);
        try
        {
            await ReadJpegAsync(host, request, mode, path, overall.Token);
            request.Progress?.Report(100);
            if (!IsJpeg(path))
            {
                throw new InvalidOperationException("Le scanner n'a pas renvoyé une image JPEG.");
            }

            var fileDpi = ImageHeaderDpi.TryRead(path);
            var exported = await ExportIfNeededAsync(path, request, fileDpi);
            _logger.LogEvt(LogLevel.Debug, LogEvents.AcquireFile, LogCategories.Scan, "ok",
                "Fichier Brother écrit, dpi d'en-tête : {Dpi}", fileDpi);
            return exported;
        }
        catch (Exception exception) when (exception is not InvalidOperationException)
        {
            // L'échec lui-même est journalisé une seule fois, par l'appelant (SCAN-ACQ-001), avec cette exception en cause.
            DeleteQuietly(path);
            throw new InvalidOperationException("L'acquisition réseau a été interrompue.", exception);
        }
        catch
        {
            DeleteQuietly(path);
            throw;
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task ReadJpegAsync(string host, ScanRequest request, string mode, string path, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        request.Stage?.Report(ScanStage.WaitingForScanner);
        await using var stream = await OpenAsync(host, clock, _timings.ScanReady, cancellationToken);
        var lease = await LeaseAsync(stream, request.DpiX, mode, clock, _timings.ScanReady, request.DpiY, cancellationToken);
        _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherScan, LogCategories.Scan, "bail",
            "Acquisition Brother demandée {AskX}x{AskY}, exécutée {DpiX}x{DpiY}, zone {Width}x{Height} px, scanner prêt en {DurationMs} ms, {SinceLastPageMs} ms après la page précédente",
            request.DpiX,
            request.DpiY,
            lease.DpiX,
            lease.DpiY,
            lease.WidthPx,
            lease.HeightPx,
            clock.ElapsedMilliseconds,
            SinceLastPageMs());
        request.Stage?.Report(ScanStage.Scanning);
        request.Progress?.Report(8);

        var command = BrotherScanProtocol.CreateCommand(
            "X",
            ("R", lease.DpiX + "," + lease.DpiY),
            ("M", mode),
            ("C", "JPEG"),
            ("J", "MID"),
            ("B", "50"),
            ("N", "50"),
            ("A", "0,0," + lease.WidthPx + "," + lease.HeightPx));
        try
        {
            await stream.WriteAsync(command, cancellationToken);
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, useAsync: true))
            {
                await ReadPageAsync(stream, file, lease.WidthPx, lease.HeightPx, request.Progress, _timings.PageIdle, cancellationToken);
            }
        }
        catch (TimeoutException exception)
        {
            throw Silent(ScannerSilentException.Silent, clock, exception);
        }
        catch (Exception exception) when (exception is EndOfStreamException || IsConnectionLost(exception))
        {
            throw Silent(ScannerSilentException.Interrupted, clock, exception);
        }

        _lastPageEnd = Stopwatch.GetTimestamp();
        await ReadSessionEndAsync(stream, cancellationToken);
    }

    /// <summary>
    /// Ouvre la session. Le scanner qui finit une page refuse (<c>-NG 401</c>) ou rejette la connexion : on insiste jusqu'au délai.
    /// </summary>
    private async Task<Stream> OpenAsync(string host, Stopwatch clock, TimeSpan ready, CancellationToken cancellationToken)
    {
        for (var refusals = 0; ; refusals++)
        {
            Stream stream;
            try
            {
                stream = await _connect(host, cancellationToken);
            }
            catch (Exception exception) when ((exception is IOException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
            {
                throw Silent(ScannerSilentException.Unreachable, clock, exception);
            }

            string cause;
            Exception? failure = null;
            try
            {
                var buffer = new byte[128];
                var read = await ReadSomeAsync(stream, buffer, Remaining(clock, ready), cancellationToken);
                var banner = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                var accepted = banner.Contains("+OK", StringComparison.Ordinal);
                if (accepted || refusals == 0)
                {
                    // Nombre d'octets seulement, pas le contenu de la bannière (Q17). Premier refus, puis l'issue : pas une
                    // ligne par essai.
                    _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherBanner, LogCategories.Scan, accepted ? "ok" : "refus",
                        "Bannière Brother ({Count} octets), {Refusals} refus avant", read, refusals);
                }

                if (accepted)
                {
                    return stream;
                }

                cause = ScannerSilentException.Busy;
            }
            catch (TimeoutException exception)
            {
                cause = ScannerSilentException.Silent;
                failure = exception;
            }
            catch (Exception exception) when (IsConnectionLost(exception))
            {
                cause = ScannerSilentException.Interrupted;
                failure = exception;
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }

            await stream.DisposeAsync();
            if (clock.Elapsed + _timings.Retry >= ready)
            {
                throw Silent(cause, clock, failure);
            }

            await Task.Delay(_timings.Retry, cancellationToken);
        }
    }

    private Task<BrotherLease> LeaseAsync(Stream stream, int dpi, string mode, Stopwatch clock, TimeSpan ready) =>
        LeaseAsync(stream, dpi, mode, clock, ready, dpi, CancellationToken.None);

    /// <summary>
    /// Demande le bail et attend la réponse sur la même connexion. Premier octet différent de zéro : le scanner n'est pas
    /// prêt (une page demandée à ce moment-là ne part jamais), on redemande jusqu'au délai.
    /// </summary>
    private async Task<BrotherLease> LeaseAsync(
        Stream stream,
        int dpiX,
        string mode,
        Stopwatch clock,
        TimeSpan ready,
        int dpiY,
        CancellationToken cancellationToken)
    {
        var command = BrotherScanProtocol.CreateCommand(
            "I",
            ("R", dpiX + "," + dpiY),
            ("M", mode));
        var buffer = new byte[512];
        for (var attempt = 0; ; attempt++)
        {
            int read;
            try
            {
                await stream.WriteAsync(command, cancellationToken);
                read = await ReadSomeAsync(stream, buffer, Remaining(clock, ready), cancellationToken);
            }
            catch (TimeoutException exception)
            {
                throw Silent(ScannerSilentException.Silent, clock, exception);
            }
            catch (Exception exception) when (IsConnectionLost(exception))
            {
                throw Silent(ScannerSilentException.Interrupted, clock, exception);
            }

            if (read == 0)
            {
                throw Silent(ScannerSilentException.Interrupted, clock, null);
            }

            if (buffer[0] == 0)
            {
                return BrotherScanProtocol.TryParseLease(buffer.AsSpan(0, read), out var lease) && lease is not null
                    ? lease
                    : throw new InvalidOperationException("Le scanner n'a pas indiqué de résolution utilisable.");
            }

            if (attempt == 0)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherBusy, LogCategories.Scan, "pas-pret",
                    "Scanner Brother pas encore prêt (état {State}), nouvelles demandes jusqu'au délai",
                    buffer[0].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }

            if (clock.Elapsed + _timings.Retry >= ready)
            {
                throw Silent(ScannerSilentException.Busy, clock, null);
            }

            await Task.Delay(_timings.Retry, cancellationToken);
        }
    }

    /// <summary>
    /// Lit la clôture que le scanner envoie après la page (8 octets, puis <c>0x80</c> environ 50 ms plus tard). Fermer avant
    /// coupe la connexion brutalement : l'appareil rejette alors la session suivante et peut ignorer la page demandée.
    /// La page est déjà complète : une clôture absente ne fait pas échouer le scan.
    /// </summary>
    private async Task ReadSessionEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[64];
        var total = 0;
        var result = "sans-cloture";
        try
        {
            while (total < 256)
            {
                var read = await ReadSomeAsync(stream, buffer, _timings.SessionEnd, cancellationToken);
                total += read;
                if (read == 0)
                {
                    break;
                }

                if (buffer[read - 1] == SessionClosed)
                {
                    result = "cloture";
                    break;
                }
            }
        }
        catch (Exception exception) when (exception is TimeoutException || IsConnectionLost(exception))
        {
            // Cas attendu : la ligne ci-dessous dit « sans-cloture », la page est gardée.
        }

        _logger.LogEvt(LogLevel.Debug, LogEvents.BrotherScan, LogCategories.Scan, result,
            "Fin de session Brother : {Count} octet(s) après la page", total);
    }

    private static async Task<ScanResult> ExportIfNeededAsync(string jpegPath, ScanRequest request, int? fileDpi)
    {
        if (request.Preview || !ScanFormats.IsDerived(request.FormatId))
        {
            return new ScanResult
            {
                FilePath = jpegPath,
                RequestedDpiX = request.DpiX,
                RequestedDpiY = request.DpiY,
                FileDpi = fileDpi,
                DisplayPath = jpegPath,
            };
        }

        var format = ScanFormats.Brother.First(item => item.Id == request.FormatId);
        var exported = Path.Combine(request.OutputDirectory, ScanFileNames.Build(false, format.Extension));
        try
        {
            await ScanExporter.ExportAsync(jpegPath, exported, format.Id, request.DpiX, request.DpiY);
            Directory.CreateDirectory(AppPaths.Preview);
            var display = Path.Combine(AppPaths.Preview, Path.GetFileName(jpegPath));
            File.Move(jpegPath, display, overwrite: true);
            return new ScanResult
            {
                FilePath = exported,
                RequestedDpiX = request.DpiX,
                RequestedDpiY = request.DpiY,
                FileDpi = fileDpi,
                DisplayPath = display,
            };
        }
        catch
        {
            DeleteQuietly(exported);
            throw;
        }
    }

    private async Task<Stream> ConnectAsync(string host, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(host, out var address) || !IsLan(address))
        {
            throw new InvalidOperationException("Adresse du scanner refusée.");
        }

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var timeout = new CancellationTokenSource(_timings.Connect);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            await socket.ConnectAsync(address, BrotherScanProtocol.Port, linked.Token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (SocketException exception)
        {
            socket.Dispose();
            // Le message d'une SocketException de connexion porte l'adresse et le port du scanner :
            // il ne doit jamais atteindre le journal (Q-1). On garde le code d'erreur, pas l'adresse.
            throw new IOException(
                "Port Brother injoignable (" + exception.SocketErrorCode + ", code " + exception.NativeErrorCode + ").",
                exception.HResult);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static async Task ReadPageAsync(
        Stream stream,
        Stream file,
        int width,
        int height,
        IProgress<int>? progress,
        TimeSpan idle,
        CancellationToken cancellationToken)
    {
        var header = new byte[2];
        var rest = new byte[10];
        long total = 0;
        var shown = 0;
        while (true)
        {
            await ReadExactlyAsync(stream, header, idle, cancellationToken);
            if (header[0] is PageEnd or SessionClosed)
            {
                return;
            }

            await ReadExactlyAsync(stream, rest, idle, cancellationToken);
            var length = BinaryPrimitives.ReadUInt16LittleEndian(rest.AsSpan(8));
            if (length == 0)
            {
                continue;
            }

            total += length;
            if (total > MaxPageBytes)
            {
                throw new InvalidOperationException("La page dépasse la taille admise.");
            }

            var payload = new byte[length];
            await ReadExactlyAsync(stream, payload, idle, cancellationToken);
            await file.WriteAsync(payload, cancellationToken);
            var percent = ScanThroughput.Percent(total, width, height);
            if (percent != shown)
            {
                shown = percent;
                progress?.Report(percent);
            }
        }
    }

    /// <summary>Lecture bornée dans le temps : <see cref="TimeoutException"/> au bout du délai, jamais confondue avec une annulation.</summary>
    private static async Task<int> ReadSomeAsync(Stream stream, Memory<byte> buffer, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            return await stream.ReadAsync(buffer, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Le scanner n'a rien envoyé dans le délai.");
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, TimeSpan idle, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await ReadSomeAsync(stream, buffer.AsMemory(offset), idle, cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("Le scanner a fermé la connexion avant la fin de la page.");
            }

            offset += read;
        }
    }

    private static TimeSpan Remaining(Stopwatch clock, TimeSpan limit)
    {
        var left = limit - clock.Elapsed;
        return left > TimeSpan.FromMilliseconds(1) ? left : TimeSpan.FromMilliseconds(1);
    }

    private static bool IsConnectionLost(Exception exception) =>
        exception is SocketException || exception is IOException { InnerException: SocketException };

    private static ScannerSilentException Silent(string cause, Stopwatch clock, Exception? inner) =>
        new(cause, clock.ElapsedMilliseconds, "Le scanner ne répond pas.", inner);

    private long? SinceLastPageMs() =>
        _lastPageEnd == 0 ? null : (long)Stopwatch.GetElapsedTime(_lastPageEnd).TotalMilliseconds;

    private static bool IsJpeg(string path)
    {
        Span<byte> signature = stackalloc byte[2];
        using var stream = File.OpenRead(path);
        return stream.Read(signature) == 2 && signature[0] == 0xFF && signature[1] == 0xD8;
    }

    private static bool IsLan(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        if (bytes[0] == 10)
        {
            return true;
        }

        if (bytes[0] == 192 && bytes[1] == 168)
        {
            return true;
        }

        return bytes[0] == 172 && bytes[1] is >= 16 and <= 31;
    }

    private static void DeleteQuietly(string path)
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
            AppLog.For(nameof(BrotherScanClient)).Evt(LogEvents.AcquireFile, LogCategories.Scan, "fichier-garde")
                .Warning(exception, "Fichier partiel impossible à supprimer");
        }
    }
}
