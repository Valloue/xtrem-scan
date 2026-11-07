using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Serilog;

namespace Xtrem.Logging;

/// <summary>
/// Télémétrie (D-TELEMETRIE, rule telemetrie.md) : réglages de l'envoi des journaux au serveur d'analyse.
/// Sans jeton (absent au build), rien n'est envoyé, sans erreur.
/// </summary>
public sealed class XtremTelemetryOptions
{
    /// <summary>Récepteur de la suite (contrat 1.0.1, PROTOCOLE.md).</summary>
    public const string DefaultEndpoint = "https://logs.valloue.fr/v1/logs";

    /// <summary>Jeton de l'app : <c>Xtrem.Logging.Generated.XtremLogsToken.Value</c> (posé au build par Xtrem.Logging.targets).</summary>
    public string? Token { get; init; }

    /// <summary>HTTPS obligatoire ; HTTP accepté seulement en boucle locale (tests).</summary>
    public string Endpoint { get; init; } = DefaultEndpoint;

    /// <summary>Intervalle entre deux passes d'envoi.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Durée maximale de la dernière passe, à la fermeture de l'app (module 1.4.0). Au-delà, l'envoi en cours est
    /// abandonné : le lot reste sur disque et part au lancement suivant. <see cref="TimeSpan.Zero"/> = pas de dernière passe.
    /// </summary>
    public TimeSpan FinalPassTimeout { get; init; } = TimeSpan.FromSeconds(4);
}

/// <summary>
/// Envoie le .clef au récepteur : toutes les lignes (journal détaillé compris), à l'identique, en lots NDJSON gzip.
/// Seule exception : les lignes DEBUG de l'envoi lui-même (TEL-*), qui sinon se renverraient à chaque passe.
/// Un seul process de l'app envoie (mutex), les autres instances écrivent seulement le journal.
/// Lot écrit sur disque avant l'envoi : un nouvel essai réutilise le même X-Xtrem-Lot-Id, même après redémarrage.
/// Réglage coupé : plus aucun envoi, lots en attente supprimés, lignes écrites pendant la coupure jamais envoyées.
/// </summary>
public sealed class TelemetryUploader : IDisposable
{
    public const long MaxCompressedBytes = 1024 * 1024;     // conseillé par le récepteur (plafond 2 Mo)
    public const long MaxUncompressedBytes = 4 * 1024 * 1024; // marge sous le plafond de 32 Mo
    public const int MaxLineBytes = 1024 * 1024;
    public const int MaxSessionsPerLot = 20;
    private const int MaxRoundsPerPass = 10;

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    private readonly ILogger _log;
    private readonly string _prefix;
    private readonly string _logDirectory;
    private readonly string _pendingDirectory;
    private readonly string _stateFile;
    private readonly string _mutexName;
    private readonly string? _token;
    private readonly Uri? _endpoint;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _finalPassTimeout;
    private readonly HttpClient? _http;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _finished = new(false);
    private volatile bool _finalPass;
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread? _thread;
    private readonly object _stateGate = new();
    private volatile bool _halted;
    private bool _choiceUnknownLogged;
    private TelemetryState? _unsavedState;
    private bool _stateSaveFailureLogged;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;
    private int _failures;

    internal TelemetryUploader(
        XtremTelemetryOptions? options,
        string appName,
        string version,
        string eventPrefix,
        string logDirectory,
        ILogger log)
    {
        _log = log;
        _prefix = eventPrefix;
        _logDirectory = logDirectory;
        var stateDirectory = Path.Combine(Directory.GetParent(logDirectory)?.FullName ?? logDirectory, "telemetry");
        _pendingDirectory = Path.Combine(stateDirectory, "pending");
        _stateFile = Path.Combine(stateDirectory, "state.json");
        _mutexName = $@"Local\Xtrem.{appName}.Telemetry";
        _interval = options?.Interval > TimeSpan.Zero ? options.Interval : TimeSpan.FromMinutes(1);
        _finalPassTimeout = options is null ? TimeSpan.FromSeconds(4)
            : options.FinalPassTimeout > TimeSpan.Zero ? options.FinalPassTimeout : TimeSpan.Zero;

        if (string.IsNullOrWhiteSpace(options?.Token))
        {
            Evt("001", "inactif").Debug("Télémétrie inactive : aucun jeton au build");
            return;
        }

        if (!TryParseEndpoint(options.Endpoint, out var endpoint))
        {
            Evt("001", "refuse").Warning("Télémétrie inactive : adresse du récepteur refusée (HTTPS obligatoire)");
            return;
        }

        _token = options.Token.Trim();
        _endpoint = endpoint;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd($"{appName}/{version}");

        try
        {
            Directory.CreateDirectory(_pendingDirectory);
            // Premier lancement avec la télémétrie : on part de la fin des journaux existants (rien d'antérieur n'est envoyé).
            lock (_stateGate)
            {
                if (TelemetryState.Load(_stateFile) is null)
                {
                    var state = new TelemetryState();
                    SkipToEnd(state);
                    state.Save(_stateFile);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Evt("008", "echec").Warning(ex, "Télémétrie : état local illisible ou non écrit");
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "Xtrem.Telemetry" };
        _thread.Start();
        Evt("001", "actif").Debug("Télémétrie prête, envoi toutes les {IntervalS} s", (int)_interval.TotalSeconds);
    }

    /// <summary>
    /// Choix de l'utilisateur (<c>settings.ReadTelemetryChoice</c>), relu avant chaque envoi. Tant qu'il n'est pas branché,
    /// rien n'est envoyé. Vrai : envoi. Faux : coupure par l'utilisateur, file vidée. <c>null</c> (ou exception) : choix
    /// inconnu pour l'instant (réglages verrouillés) ; rien ne part, et rien n'est perdu : ni la file, ni les positions
    /// (module 1.4.4 : un verrou passager ne vaut pas retrait du consentement).
    /// </summary>
    public Func<bool?>? IsEnabled { get; set; }

    /// <summary>Un jeton valide est présent : l'envoi peut avoir lieu.</summary>
    public bool IsConfigured => _thread is not null;

    /// <summary>À appeler quand le réglage change : passe immédiate (coupure → file vidée tout de suite).</summary>
    public void Refresh()
    {
        if (_thread is not null)
            _wake.Set();
    }

    /// <summary>
    /// Fermeture : une dernière passe envoie la fin de session (ligne d'arrêt comprise), sinon une app ouverte
    /// quelques minutes n'envoyait sa fin qu'au lancement suivant. Bornée par <see cref="XtremTelemetryOptions.FinalPassTimeout"/> :
    /// au-delà, l'envoi est coupé et le lot, déjà sur disque, part au lancement suivant. Réglage relu comme à chaque passe.
    /// </summary>
    public void Dispose()
    {
        if (_thread is null)
            return;

        if (_finalPassTimeout > TimeSpan.Zero)
        {
            _finalPass = true;
            _wake.Set();
            _finished.Wait(_finalPassTimeout);
        }

        _stop.Cancel();
        _wake.Set();
        _thread.Join(TimeSpan.FromSeconds(2));
        _http?.Dispose();
    }

    private void Run()
    {
        using var mutex = new Mutex(false, _mutexName);
        var owner = false;
        var handles = new[] { _wake, _stop.Token.WaitHandle };
        try
        {
            // Laisse le démarrage de l'app se faire avant la première passe.
            WaitHandle.WaitAny(handles, _interval < TimeSpan.FromSeconds(20) ? _interval : TimeSpan.FromSeconds(20));
            while (!_stop.IsCancellationRequested)
            {
                // Lu avant la passe : une fermeture demandée pendant une passe en relance une (lignes écrites entre-temps).
                var final = _finalPass;
                owner = owner || TryAcquire(mutex);
                if (owner)
                {
                    try
                    {
                        Pass();
                    }
                    catch (Exception ex)
                    {
                        Evt("008", "echec").Warning(ex, "Télémétrie : passe d'envoi interrompue");
                    }
                }

                if (final)
                    break;

                WaitHandle.WaitAny(handles, _interval);
            }
        }
        finally
        {
            _finished.Set();
            if (owner)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Déjà libéré.
                }
            }
        }
    }

    private static bool TryAcquire(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            return true; // l'instance précédente s'est arrêtée sans le rendre : il est à nous
        }
    }

    private void Pass()
    {
        var isEnabled = IsEnabled;
        if (isEnabled is null)
            return;

        lock (_stateGate)
        {
            // Position pas encore écrite (state.json tenu ouvert par un lecteur) : elle fait foi, le fichier est en retard.
            var state = _unsavedState ?? TelemetryState.Load(_stateFile);
            if (state is null)
            {
                // État perdu : on repart de la fin plutôt que de renvoyer 14 jours de journaux.
                // Fichier verrouillé : Save échoue, la passe s'arrête, rien n'est perdu.
                state = new TelemetryState();
                SkipToEnd(state);
                state.Save(_stateFile);
            }
            else if (_unsavedState is not null)
            {
                SaveState(state);
            }

            var choice = ReadChoice(isEnabled);
            if (choice is null)
                return;

            if (choice == false)
            {
                OptOut(state);
                return;
            }

            if (state.OptedOut)
            {
                // Réactivée : les lignes écrites pendant la coupure ne partent jamais.
                SkipToEnd(state);
                state.OptedOut = false;
                SaveState(state);
                // Ce que le module sait : le choix relu est « activé » (fichier ou clé absents compris). Il ne sait pas qui l'a posé.
                Evt("006", "reactive").Debug("Télémétrie : choix relu activé, envoi repris, lignes écrites pendant la coupure sautées");
            }

            if (_halted || DateTimeOffset.UtcNow < _notBefore)
                return;

            for (var round = 0; round < MaxRoundsPerPass; round++)
            {
                foreach (var lot in PendingLots())
                {
                    choice = ReadChoice(isEnabled);
                    if (choice is null)
                        return;

                    if (choice == false)
                    {
                        OptOut(state);
                        return;
                    }

                    if (!Send(lot))
                        return;
                }

                if (!BuildLots(state))
                    return;
            }
        }
    }

    /// <summary>Choix relu. Null : inconnu (réglage illisible, verrou) ; on n'envoie pas, on ne supprime rien. Une ligne DEBUG par période.</summary>
    private bool? ReadChoice(Func<bool?> isEnabled)
    {
        bool? choice;
        try
        {
            choice = isEnabled();
        }
        catch
        {
            choice = null;
        }

        if (choice is null && !_choiceUnknownLogged)
        {
            _choiceUnknownLogged = true;
            Evt("009", "inconnu").Debug("Télémétrie : choix de l'utilisateur illisible pour l'instant, envoi remis, file gardée");
        }
        else if (choice is not null)
        {
            _choiceUnknownLogged = false;
        }

        return choice;
    }

    private void OptOut(TelemetryState state)
    {
        var dropped = 0;
        foreach (var lot in PendingLots())
        {
            if (TryDelete(lot))
                dropped++;
        }

        var wasOptedOut = state.OptedOut;
        SkipToEnd(state);
        state.OptedOut = true;
        SaveState(state);
        if (!wasOptedOut || dropped > 0)
            Evt("006", "coupe").Debug("Télémétrie : choix relu désactivé, envoi arrêté, {DroppedLots} lot(s) en attente supprimé(s)", dropped);
    }

    /// <summary>
    /// Écrit la position lue. Échec (state.json tenu ouvert par un lecteur, droits) : position gardée en mémoire et réécrite
    /// à la passe suivante ; sans cela, les mêmes lignes repartiraient à chaque passe sous de nouveaux identifiants de lot.
    /// </summary>
    private void SaveState(TelemetryState state)
    {
        try
        {
            state.Save(_stateFile);
            _unsavedState = null;
            _stateSaveFailureLogged = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unsavedState = state;
            if (!_stateSaveFailureLogged)
            {
                _stateSaveFailureLogged = true;
                Evt("008", "echec").Warning(ex, "Télémétrie : position non écrite, gardée en mémoire jusqu'à la prochaine écriture réussie");
            }
        }
    }

    private void SkipToEnd(TelemetryState state)
    {
        state.Offsets.Clear();
        foreach (var file in ClefFiles())
        {
            try
            {
                state.Offsets[Path.GetFileName(file)] = new FileInfo(file).Length;
            }
            catch (IOException)
            {
                // Fichier en rotation : repris à la passe suivante.
            }
        }
    }

    private IEnumerable<string> ClefFiles() =>
        Directory.Exists(_logDirectory)
            ? Directory.EnumerateFiles(_logDirectory, "log-*.clef").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
            : Enumerable.Empty<string>();

    private string[] PendingLots() =>
        Directory.Exists(_pendingDirectory)
            ? Directory.GetFiles(_pendingDirectory, "*.ndjson.gz").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    /// <summary>Lit les nouvelles lignes complètes et les range en lots sur disque. Faux s'il n'y a rien de neuf.</summary>
    private bool BuildLots(TelemetryState state)
    {
        var lines = new List<byte[]>();
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        long size = 0;
        var full = false;
        var moved = false;

        var files = ClefFiles().ToList();
        var names = files.Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in state.Offsets.Keys.Where(k => !names.Contains(k)).ToList())
        {
            state.Offsets.Remove(gone);
            moved = true;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            state.Offsets.TryGetValue(name, out var offset);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset > stream.Length)
                offset = 0; // fichier recréé
            stream.Seek(offset, SeekOrigin.Begin);

            foreach (var line in ReadCompleteLines(stream))
            {
                if (line.Length <= MaxLineBytes && TryReadLine(line, out var level, out var sid, out var evt)
                    && !IsOwnMechanics(level, evt))
                {
                    if ((!sessions.Contains(sid) && sessions.Count >= MaxSessionsPerLot) || size + line.Length > MaxUncompressedBytes)
                    {
                        full = true;
                        break;
                    }

                    lines.Add(line);
                    sessions.Add(sid);
                    size += line.Length;
                }

                offset += line.Length;
                moved = true;
            }

            state.Offsets[name] = offset;
            if (full)
                break;
        }

        if (lines.Count > 0)
            WriteLots(lines);
        if (moved)
            SaveState(state);
        return lines.Count > 0;
    }

    /// <summary>Lignes terminées par \n uniquement : une ligne en cours d'écriture attend la passe suivante.</summary>
    private static IEnumerable<byte[]> ReadCompleteLines(Stream stream)
    {
        var buffer = new byte[64 * 1024];
        var current = new MemoryStream();
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n')
                    continue;

                current.Write(buffer, start, i - start + 1);
                yield return current.ToArray();
                current.SetLength(0);
                start = i + 1;
            }

            current.Write(buffer, start, read - start);
        }
    }

    /// <summary>Ligne DEBUG de l'envoi (lot envoyé, reporté…) : jamais envoyée, sinon chaque passe en produirait une nouvelle.</summary>
    private static bool IsOwnMechanics(string level, string evt) =>
        level is "Debug" or "Verbose" && evt.Contains("-TEL-", StringComparison.Ordinal);

    private static bool TryReadLine(byte[] line, out string level, out string sid, out string evt)
    {
        level = sid = evt = "";
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("lvl", out var lvl) || lvl.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("sid", out var s) || s.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("app", out var app) || app.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("iid", out var iid) || iid.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            level = lvl.GetString()!;
            sid = s.GetString()!;
            if (root.TryGetProperty("evt", out var e) && e.ValueKind == JsonValueKind.String)
                evt = e.GetString()!;
            return sid.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Un lot par fichier, nom = horodatage + identifiant (ordre d'envoi et X-Xtrem-Lot-Id stables).</summary>
    private void WriteLots(List<byte[]> lines)
    {
        var compressed = Compress(lines);
        if (compressed.Length > MaxCompressedBytes && lines.Count > 1)
        {
            var half = lines.Count / 2;
            WriteLots(lines.GetRange(0, half));
            WriteLots(lines.GetRange(half, lines.Count - half));
            return;
        }

        var name = $"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():D}.ndjson.gz";
        var path = Path.Combine(_pendingDirectory, name);
        Directory.CreateDirectory(_pendingDirectory);
        File.WriteAllBytes(path + ".tmp", compressed);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static byte[] Compress(List<byte[]> lines)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            foreach (var line in lines)
                gzip.Write(line, 0, line.Length);
        }

        return output.ToArray();
    }

    private static string LotId(string path)
    {
        var name = Path.GetFileName(path);
        var dash = name.IndexOf('-');
        return name[(dash + 1)..^".ndjson.gz".Length];
    }

    /// <summary>Envoie un lot. Vrai : on peut continuer ; faux : on s'arrête pour cette passe.</summary>
    private bool Send(string lot)
    {
        byte[] body;
        try
        {
            body = File.ReadAllBytes(lot);
        }
        catch (IOException)
        {
            return false;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        int status;
        RetryConditionHeaderValue? retryAfter;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
            request.Content.Headers.ContentEncoding.Add("gzip");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.Add("X-Xtrem-Lot-Id", LotId(lot));
            using var response = _http!.Send(request, _stop.Token);
            status = (int)response.StatusCode;
            retryAfter = response.Headers.RetryAfter;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (_stop.IsCancellationRequested)
                return false;

            Postpone(null, "reseau");
            return false;
        }

        switch (status)
        {
            case >= 200 and < 300:
                TryDelete(lot);
                _failures = 0;
                Evt("002", "ok").ForContext("DurationMs", watch.ElapsedMilliseconds)
                    .Debug("Télémétrie : lot envoyé ({Bytes} octets)", body.Length);
                return true;

            case 400 or 415:
                TryDelete(lot);
                Evt("003", "abandon").Warning("Télémétrie : lot refusé par le récepteur (HTTP {Status}), abandonné", status);
                return true;

            case 401:
                _halted = true;
                Evt("004", "jeton-refuse").Warning("Télémétrie : jeton refusé (HTTP 401), envois arrêtés pour la session");
                return false;

            case 413:
                Split(lot);
                return true;

            default:
                // 429, 503, 507 et toute autre réponse : même lot plus tard.
                Postpone(retryAfter, status.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return false;
        }
    }

    private void Postpone(RetryConditionHeaderValue? retryAfter, string reason)
    {
        _failures++;
        var delay = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null)
            ?? TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(_failures - 1, 6))));
        if (delay < TimeSpan.Zero)
            delay = TimeSpan.Zero;
        if (delay > MaxRetryDelay)
            delay = MaxRetryDelay;

        _notBefore = DateTimeOffset.UtcNow + delay;
        Evt("005", "reporte").Debug("Télémétrie : envoi reporté de {DelayS} s ({Reason})", (int)delay.TotalSeconds, reason);
    }

    /// <summary>413 : le lot est coupé en deux nouveaux lots ; une ligne seule trop grosse est abandonnée.</summary>
    private void Split(string lot)
    {
        var lines = new List<byte[]>();
        using (var input = new GZipStream(File.OpenRead(lot), CompressionMode.Decompress))
            lines.AddRange(ReadCompleteLines(input));

        if (lines.Count > 1)
        {
            var half = lines.Count / 2;
            WriteLots(lines.GetRange(0, half));
            WriteLots(lines.GetRange(half, lines.Count - half));
            Evt("007", "redecoupe").Debug("Télémétrie : lot trop gros (HTTP 413), redécoupé en deux");
        }
        else
        {
            Evt("003", "abandon").Warning("Télémétrie : ligne trop grosse pour le récepteur (HTTP 413), abandonnée");
        }

        TryDelete(lot);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryParseEndpoint(string? value, out Uri endpoint)
    {
        endpoint = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            return false;

        endpoint = uri;
        return true;
    }

    private ILogger Evt(string number, string result) => _log.Evt($"{_prefix}-TEL-{number}", "telemetrie", result);

    /// <summary>Position déjà lue de chaque .clef (octets) et coupure par l'utilisateur.</summary>
    private sealed class TelemetryState
    {
        public Dictionary<string, long> Offsets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public bool OptedOut { get; set; }

        /// <summary>Null si l'état est absent ou illisible.</summary>
        public static TelemetryState? Load(string path)
        {
            try
            {
                var state = File.Exists(path) ? JsonSerializer.Deserialize<TelemetryState>(File.ReadAllText(path)) : null;
                if (state is null)
                    return null;

                state.Offsets = new Dictionary<string, long>(state.Offsets, StringComparer.OrdinalIgnoreCase);
                return state;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        public void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }
}
