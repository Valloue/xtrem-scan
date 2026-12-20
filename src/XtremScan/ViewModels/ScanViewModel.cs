using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;
using Xtrem.Logging;
using XtremScan.Scanning;
using XtremScan.Services;

namespace XtremScan.ViewModels;

public partial class ScanViewModel : ObservableObject
{
    private readonly IScannerService _scanner;
    private readonly ISettingsService _settings;
    private readonly ILogger<ScanViewModel> _logger;
    private bool _loadingDevices;
    private bool _applyingSource;
    private bool _suppressDpiSync;
    private bool _loadingDraft;
    private bool _publishingRotation;
    private bool _syncingZoom;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _zoomLogTimer;
    private double _zoomPending = 1;
    // Écritures du brouillon agrégées par geste (roue d'angle, glisser de l'image, curseur Zoom, « Page entière »,
    // glisser d'une vignette) : une écriture et une ligne SCAN-DOC-005 au bout du geste, pas une par mouvement.
    // Chaque geste est ouvert au plus une fois (DraftWriteGate) : une ouverture en double ne bloque jamais les écritures.
    private readonly DraftWriteGate _draftGate = new();
    // Écriture du brouillon refusée (tests n° 8, R-1) : message dans DraftWarning, propriété et InfoBar à part,
    // retiré seulement à la prochaine écriture réussie (revue n° 17, D-1 : Warning sert aux autres avertissements).
    private const string DraftWriteFailedMessage =
        "Le document en cours n'a pas pu être enregistré sur le disque. Vos dernières modifications ne seront pas reprises au prochain lancement.";
    private bool _closing;
    // Pages au début du glisser d'une vignette : écrites telles quelles si l'app se ferme pendant le glisser.
    private List<DocumentPage>? _reorderSnapshot;
    private int _progressEpoch;
    private int _dpiX;
    private int _dpiY;
    // Voie haute résolution muette, telle qu'affichée dans Warning. Null : tout répond.
    private ScanOutage? _outage;

    // Acquisition, enregistrement du PDF, reconnaissance du texte : une mise à jour ne s'installe pas pendant (D6, Q13).
    private readonly ScanCriticalActivity _critical;

    public ScanViewModel(IScannerService scanner, ISettingsService settings, ILogger<ScanViewModel> logger, DraftFlush draftFlush,
        ScanCriticalActivity critical)
    {
        _scanner = scanner;
        _settings = settings;
        _logger = logger;
        _critical = critical;
        // L'App écrit, à la fermeture, le brouillon d'un geste encore en attente, sans tenir ce ViewModel (DI validée au build).
        draftFlush.Register(FlushDraft);
        Pages.CollectionChanged += (_, _) => PersistOrDefer();
        LoadDraft();
        // Après le brouillon : aperçus et copies d'affichage que le document en cours n'utilise pas, supprimés en fond
        // (règle sûre : Services/PreviewCleanup.cs), sans bloquer le démarrage.
        _ = PreviewCleanup.StartAsync(Pages.Select(page => page.JpegPath).ToList());
    }

    public ObservableCollection<DocumentPage> Pages { get; } = [];

    public IReadOnlyList<ScannerDevice> Devices { get; private set; } = [];

    public IReadOnlyList<ScanSourceCapabilities> Sources { get; private set; } = [];

    public IReadOnlyList<int> ResolutionChoices { get; private set; } = [];

    public IReadOnlyList<NamedValue> ColorModes { get; private set; } = [];

    public IReadOnlyList<NamedValue> BitDepths { get; private set; } = [];

    public IReadOnlyList<ScanFormat> Formats { get; private set; } = [];

    [ObservableProperty]
    public partial ScannerDevice? SelectedDevice { get; set; }

    [ObservableProperty]
    public partial ScanSourceCapabilities? SelectedSource { get; set; }

    [ObservableProperty]
    public partial int SelectedDpi { get; set; }

    [ObservableProperty]
    public partial NamedValue? SelectedColor { get; set; }

    [ObservableProperty]
    public partial NamedValue? SelectedDepth { get; set; }

    [ObservableProperty]
    public partial ScanFormat? SelectedFormat { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool UseResolutionList { get; set; }

    [ObservableProperty]
    public partial int MinimumDpi { get; set; }

    [ObservableProperty]
    public partial int MaximumDpi { get; set; } = 1;

    [ObservableProperty]
    public partial int StepDpi { get; set; } = 1;

    [ObservableProperty]
    public partial string ResolutionSummary { get; set; } = "";

    [ObservableProperty]
    public partial string OpticalSummary { get; set; } = "";

    [ObservableProperty]
    public partial string Status { get; set; } = "Choisis un scanner.";

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string? Warning { get; set; }

    /// <summary>
    /// Échec d'écriture du brouillon (<c>session.json</c>) : affiché dans sa propre InfoBar, tant que l'échec dure.
    /// Seule une écriture réussie le retire ; aucun autre message ne le touche, et il ne touche pas <see cref="Warning"/>.
    /// </summary>
    [ObservableProperty]
    public partial string? DraftWarning { get; set; }

    [ObservableProperty]
    public partial ImageSource? Preview { get; set; }

    [ObservableProperty]
    public partial DocumentPage? SelectedPage { get; set; }

    [ObservableProperty]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    public partial int ScanPercent { get; set; }

    public bool CanRecognizeText => !IsBusy && Pages.Count > 0;

    public bool HasDocument => Pages.Count > 0;

    public string ScanPercentText => ScanPercent + " %";

    public string ScanLabel => SelectedFormat?.Id == ScanFormats.Pdf ? "Ajouter une page" : "Scanner";

    [ObservableProperty]
    public partial string OcrSummary { get; set; } = "";

    [ObservableProperty]
    public partial double RotationDegrees { get; set; }

    public async Task InitializeAsync()
    {
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogEvt(LogLevel.Debug, LogEvents.DeviceList, LogCategories.Usage, "debut", "Actualisation des scanners");
        try
        {
            IsBusy = true;
            Error = null;
            var devices = await _scanner.ListDevicesAsync();
            _logger.LogEvt(LogLevel.Information, LogEvents.DeviceList, LogCategories.Usage, devices.Count == 0 ? "aucun" : "ok",
                "Scanners trouvés : {Count} en {DurationMs} ms", devices.Count, clock.ElapsedMilliseconds);
            Devices = devices;
            OnPropertyChanged(nameof(Devices));
            var preferred = devices.FirstOrDefault(device => device.Id == _settings.Current.LastDeviceId) ?? devices.FirstOrDefault();
            _loadingDevices = true;
            SelectedDevice = preferred;
            _loadingDevices = false;
            Status = devices.Count == 0
                ? "Aucun scanner détecté. Branche l'imprimante, installe son pilote, puis actualise."
                : devices.Count + " scanner(s).";
            if (preferred is not null)
            {
                await LoadSourcesAsync(preferred.Id);
            }
        }
        catch (Exception exception)
        {
            _logger.LogEvt(LogLevel.Error, exception, LogEvents.DeviceList, LogCategories.Usage, "echec",
                "Liste des scanners impossible");
            Error = "Impossible de lister les scanners.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedDeviceChanged(ScannerDevice? value)
    {
        if (_loadingDevices || value is null)
        {
            if (value is null)
            {
                Sources = [];
                OnPropertyChanged(nameof(Sources));
                SelectedSource = null;
            }

            return;
        }

        // ID WIA seulement (ni nom affiché, ni adresse).
        _logger.LogEvt(LogLevel.Information, LogEvents.DeviceSelect, LogCategories.Usage, "ok",
            "Scanner choisi : {Device}", value.Id);
        _settings.Update(s => s.LastDeviceId = value.Id);
        _ = LoadSourcesAsync(value.Id);
    }

    partial void OnSelectedSourceChanged(ScanSourceCapabilities? value)
    {
        if (value is null)
        {
            return;
        }

        _logger.LogEvt(LogLevel.Debug, LogEvents.ScanSetting, LogCategories.Usage, "source",
            "Source {Source} : {MinX}-{MaxX} dpi", value.Kind.ToString(), value.Horizontal.Minimum, value.Horizontal.Maximum);
        ColorModes = value.ColorModes;
        BitDepths = value.BitDepths;
        Formats = value.Formats;
        OnPropertyChanged(nameof(ColorModes));
        OnPropertyChanged(nameof(BitDepths));
        OnPropertyChanged(nameof(Formats));

        _applyingSource = true;
        SelectedColor = ColorModes.FirstOrDefault(mode => mode.Value == _settings.Current.LastColorMode)
            ?? ColorModes.FirstOrDefault(mode => mode.Value == 3)
            ?? ColorModes.FirstOrDefault();
        SelectedDepth = BitDepths.FirstOrDefault(mode => mode.Value == 24) ?? BitDepths.LastOrDefault();
        SelectedFormat = Formats.FirstOrDefault(format => format.Id == _settings.Current.LastFormatId) ?? Formats.FirstOrDefault();
        if (_settings.Current.LastDpiX is int savedX && savedX > 0)
        {
            _dpiX = savedX;
            _dpiY = _settings.Current.LastDpiY ?? savedX;
        }

        _applyingSource = false;
        OnPropertyChanged(nameof(ScanLabel));
        BindResolution(value, useOpticalDefault: !(_settings.Current.LastDpiX is int stored && stored > 0));
        _outage = value.Outage;
        Warning = value.Outage is { } outage
            ? outage.Message
            : value.Horizontal.Maximum <= 300 && value.Vertical.Maximum <= 300
            ? "Ce pilote ne déclare que " + value.Horizontal.Maximum + " dpi. Le pilote de classe Windows bride souvent les multifonctions réseau : installe le pilote du constructeur."
            : null;
    }

    partial void OnSelectedDpiChanged(int value)
    {
        if (_suppressDpiSync || SelectedSource is null)
        {
            return;
        }

        var snapped = ActiveHorizontal(SelectedSource).Snap(value);
        if (snapped != value)
        {
            SelectedDpi = snapped;
            return;
        }

        var vertical = ActiveVertical(SelectedSource).Snap(snapped);
        ApplyPair(SelectedSource, snapped, vertical);
        // DEBUG : la même notification vient aussi du chargement des capacités (pas seulement d'un choix).
        _logger.LogEvt(LogLevel.Debug, LogEvents.ScanSetting, LogCategories.Usage, "resolution",
            "Résolution {DpiX}x{DpiY} dpi", _dpiX, _dpiY);
        if (!_applyingSource)
        {
            _settings.Update(s =>
            {
                s.LastDpiX = _dpiX;
                s.LastDpiY = _dpiY;
            });
        }

        UpdateSummaries(SelectedSource);
        OnPropertyChanged(nameof(DpiBox));
    }

    public double DpiBox
    {
        get => SelectedDpi;
        set => SelectedDpi = (int)Math.Round(value);
    }

    [RelayCommand]
    private void UseMaximum()
    {
        if (SelectedSource is null)
        {
            return;
        }

        var horizontal = ActiveHorizontal(SelectedSource);
        var vertical = ActiveVertical(SelectedSource);
        _suppressDpiSync = true;
        SelectedDpi = horizontal.Maximum;
        _suppressDpiSync = false;
        ApplyPair(SelectedSource, horizontal.Maximum, vertical.Maximum);
        _logger.LogEvt(LogLevel.Information, LogEvents.ResolutionMax, LogCategories.Usage, "ok",
            "Maximum appliqué : {DpiX}x{DpiY} dpi ({Source})", _dpiX, _dpiY, SelectedSource.Kind.ToString());
        _settings.Update(s =>
        {
            s.LastDpiX = _dpiX;
            s.LastDpiY = _dpiY;
        });
        UpdateSummaries(SelectedSource);
        OnPropertyChanged(nameof(DpiBox));
    }

    [RelayCommand]
    private Task PreviewAsync() => AcquireAsync(preview: true);

    [RelayCommand]
    private Task ScanAsync() => AcquireAsync(preview: false);

    private async Task LoadSourcesAsync(string deviceId)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            IsBusy = true;
            Error = null;
            var sources = await _scanner.ReadCapabilitiesAsync(deviceId);
            _logger.LogEvt(LogLevel.Information, LogEvents.Capabilities, LogCategories.Scan, "ok",
                "Capacités lues pour {Device} : {Count} source(s), maximum {MaxX}x{MaxY} dpi en {DurationMs} ms",
                deviceId,
                sources.Count,
                sources.Count == 0 ? 0 : sources.Max(source => source.Horizontal.Maximum),
                sources.Count == 0 ? 0 : sources.Max(source => source.Vertical.Maximum),
                clock.ElapsedMilliseconds);
            if (SelectedDevice?.Id != deviceId)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.Capabilities, LogCategories.Scan, "perime",
                    "Capacités ignorées : un autre scanner a été choisi entre-temps");
                return;
            }

            Sources = sources;
            OnPropertyChanged(nameof(Sources));
            SelectedSource = sources.FirstOrDefault();
            Status = SelectedSource is null
                ? "Capacités lues."
                : SelectedSource.Label + " : " + SelectedSource.Horizontal.Minimum + " à "
                    + SelectedSource.Horizontal.Maximum + " dpi horizontal, "
                    + SelectedSource.Vertical.Minimum + " à " + SelectedSource.Vertical.Maximum + " dpi vertical.";
        }
        catch (Exception exception)
        {
            _logger.LogEvt(LogLevel.Error, exception, LogEvents.Capabilities, LogCategories.Scan, "echec",
                "Lecture des capacités impossible");
            Error = exception is InvalidOperationException ? exception.Message : "Impossible de lire les capacités de ce scanner.";
            Sources = [];
            OnPropertyChanged(nameof(Sources));
            SelectedSource = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AcquireAsync(bool preview)
    {
        if (IsBusy || SelectedDevice is null || SelectedSource is null)
        {
            return;
        }

        // Statut et erreur remis à zéro au clic, avant le sélecteur, comme pour « Enregistrer le PDF » : une annulation
        // ne laisse jamais le message d'un coup précédent (tests n° 24, D-3). Une acquisition en cours n'arrive pas ici
        // (garde IsBusy ci-dessus, commande désactivée pendant son exécution) : son statut n'est pas effacé.
        Status = "";
        Error = null;
        var buildingPdf = !preview && SelectedFormat?.Id == ScanFormats.Pdf;
        string directory;
        if (preview)
        {
            directory = AppPaths.Preview;
        }
        else if (buildingPdf)
        {
            directory = AppPaths.Document;
        }
        else
        {
            var picked = await PickFolderAsync("scan");
            if (picked.Failed)
            {
                // Sélecteur en échec (SCAN-UI-005 déjà écrit) : message, rien n'est scanné (tests n° 23, D-2).
                Error = FolderPick.FailedMessage;
                Status = "Scan non lancé.";
                return;
            }

            if (picked.Cancelled)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.Acquire, LogCategories.Usage, "annule",
                    "Scan annulé : aucun dossier choisi");
                return;
            }

            directory = picked.Path!;
        }

        var formatId = buildingPdf ? ScanFormats.Jpeg : SelectedFormat?.Id;
        // L'aperçu ne sert qu'à l'écran : résolution basse à lui. Celle choisie pour le scan n'est ni lue ni changée ici.
        var dpiX = preview ? ScanRouting.PreviewDpi(ActiveHorizontal(SelectedSource)) : _dpiX;
        var dpiY = preview ? ScanRouting.PreviewDpi(ActiveVertical(SelectedSource)) : _dpiY;
        var mode = preview ? "apercu" : buildingPdf ? "page-pdf" : "scan";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Pas de chemin ni de nom de dossier choisi par l'utilisateur : mode, source, dpi et format seulement.
        _logger.LogEvt(LogLevel.Information, LogEvents.Acquire, LogCategories.Usage, "debut",
            "Acquisition demandée : {Mode}, {Source}, {DpiX}x{DpiY} dpi, format {Format}",
            mode,
            SelectedSource.Kind.ToString(),
            dpiX,
            dpiY,
            formatId ?? "pilote");
        // Acquisition jusqu'à l'ajout de la page au PDF ou à l'affichage du résultat : pas de mise à jour pendant.
        using var critical = _critical.Begin("acquisition en cours");
        ScanResult? result = null;
        try
        {
            IsBusy = true;
            IsScanning = true;
            ScanPercent = 0;
            Error = null;
            Status = preview ? "Aperçu en cours… 0 %" : "Scan en cours… 0 %";
            Directory.CreateDirectory(directory);
            var epoch = ++_progressEpoch;
            var progress = new Progress<int>(percent =>
            {
                if (epoch != _progressEpoch)
                {
                    return;
                }

                ScanPercent = percent;
                Status = (preview ? "Aperçu en cours… " : "Scan en cours… ") + percent + " %";
            });
            var stage = new Progress<ScanStage>(step =>
            {
                if (epoch == _progressEpoch)
                {
                    Status = step == ScanStage.WaitingForScanner
                        ? "Le scanner se prépare… Après une page, il lui faut une dizaine de secondes."
                        : (preview ? "Aperçu en cours… " : "Scan en cours… ") + ScanPercent + " %";
                }
            });
            result = await _scanner.ScanAsync(new ScanRequest
            {
                DeviceId = SelectedDevice.Id,
                Source = SelectedSource.Kind,
                DpiX = dpiX,
                DpiY = dpiY,
                ColorMode = SelectedColor?.Value,
                BitDepth = SelectedDepth?.Value,
                FormatId = formatId,
                OutputDirectory = directory,
                Preview = preview,
                Progress = progress,
                Stage = stage,
            });

            _progressEpoch++;
            ShowOutage(result.Outage);
            if (buildingPdf)
            {
                AddPage(result);
                Status = "Page " + Pages.Count + " ajoutée. Pose la suivante sur la vitre, puis Ajouter une page (Ctrl+Entrée).";
            }
            else
            {
                Preview = LoadPreview(result.DisplayPath ?? result.FilePath, 1600);
                Status = preview
                    ? "Aperçu à " + dpiX + " × " + dpiY + " dpi, pour l'écran seulement. Le scan se fera à " + _dpiX + " × " + _dpiY + " dpi."
                    : Describe(result);
            }

            // Après l'ajout au document : « ok » veut dire que la page est vraiment utilisable (récap du 2026-12-19, #176).
            _logger.LogEvt(LogLevel.Information, LogEvents.Acquire, LogCategories.Usage, "ok",
                "Acquisition terminée : {Mode}, demandé {DpiX}x{DpiY}, en-tête du fichier {FileDpi} dpi, pilote Windows à la place du port Brother {FellBack}, en {DurationMs} ms",
                mode,
                result.RequestedDpiX,
                result.RequestedDpiY,
                result.FileDpi,
                result.Outage is not null,
                clock.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            _progressEpoch++;
            // « scanner-muet » à part : panne de l'appareil, à ne pas confondre avec un défaut de l'app dans le récap.
            _logger.LogEvt(LogLevel.Error, exception, LogEvents.Acquire, LogCategories.Usage,
                exception is ScannerSilentException ? "scanner-muet" : "echec",
                "Acquisition impossible ({Mode}) après {DurationMs} ms, cause {Cause}, fichier reçu {Extension} de {Bytes} octets",
                mode,
                clock.ElapsedMilliseconds,
                (exception as ScannerSilentException)?.Cause ?? "autre",
                result is null ? "aucun" : Path.GetExtension(result.FilePath),
                FileLength(result?.FilePath));
            if (buildingPdf && result is not null)
            {
                DeleteUnusedPage(result);
            }

            Error = exception is InvalidOperationException
                ? exception.Message
                : "L'acquisition a échoué. Le détail est dans le journal.";
            Status = "Échec.";
        }
        finally
        {
            IsScanning = false;
            IsBusy = false;
        }
    }

    partial void OnScanPercentChanged(int value) => OnPropertyChanged(nameof(ScanPercentText));

    partial void OnIsBusyChanged(bool value)
    {
        SaveDocumentCommand.NotifyCanExecuteChanged();
        RemovePageCommand.NotifyCanExecuteChanged();
        ClearDocumentCommand.NotifyCanExecuteChanged();
        ResetCropCommand.NotifyCanExecuteChanged();
        StraightenCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRecognizeText));
        RotateLeftCommand.NotifyCanExecuteChanged();
        RotateRightCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedFormatChanged(ScanFormat? value)
    {
        OnPropertyChanged(nameof(ScanLabel));
        if (!_applyingSource && value is not null)
        {
            _logger.LogEvt(LogLevel.Information, LogEvents.ScanSetting, LogCategories.Usage, "format",
                "Format choisi : {Format}", value.Id);
            _settings.Update(s => s.LastFormatId = value.Id);
        }
    }

    partial void OnSelectedPageChanged(DocumentPage? value)
    {
        _logger.LogEvt(LogLevel.Debug, LogEvents.PageDisplay, LogCategories.Document, "selection",
            "Page sélectionnée : {File}, quart {Quarter}, skew {Skew}°",
            value is null ? "aucune" : Path.GetFileName(value.JpegPath),
            value?.QuarterTurns ?? 0,
            value?.SkewDegrees.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? "0");
        if (value is not null)
        {
            Preview = value.Image;
        }

        RemovePageCommand.NotifyCanExecuteChanged();
        ResetCropCommand.NotifyCanExecuteChanged();
        StraightenCommand.NotifyCanExecuteChanged();
        RotateLeftCommand.NotifyCanExecuteChanged();
        RotateRightCommand.NotifyCanExecuteChanged();
        PublishRotation();
        _syncingZoom = true;
        Zoom = value is null || value.Zoom < 0.05 ? 1 : value.Zoom;
        _syncingZoom = false;
    }

    [RelayCommand(CanExecute = nameof(CanSaveDocument))]
    private async Task SaveDocumentAsync()
    {
        if (Pages.Count == 0)
        {
            return;
        }

        var withText = Pages.Count(page => page.Runs.Count > 0);
        _logger.LogEvt(LogLevel.Information, LogEvents.DocumentSave, LogCategories.Usage, "debut",
            "Enregistrement du PDF demandé : {Pages} page(s), {WithText} avec texte reconnu", Pages.Count, withText);
        // Statut et erreur remis à zéro à chaque enregistrement : jamais le « PDF enregistré » d'un coup précédent
        // à l'écran quand celui-ci n'aboutit pas (tests n° 23, D-2).
        Status = "";
        Error = null;
        var picked = await PickFolderAsync("pdf");
        if (picked.Failed)
        {
            // Sélecteur en échec (SCAN-UI-005 déjà écrit) : message, aucun PDF.
            Error = FolderPick.FailedMessage;
            Status = "PDF non enregistré.";
            return;
        }

        if (picked.Cancelled)
        {
            _logger.LogEvt(LogLevel.Information, LogEvents.DocumentSave, LogCategories.Usage, "annule",
                "Enregistrement du PDF annulé : aucun dossier choisi");
            return;
        }

        var folder = picked.Path!;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var path = Path.Combine(folder, ScanFileNames.Build(false, ".pdf"));
        using var critical = _critical.Begin("enregistrement du PDF en cours");
        try
        {
            IsBusy = true;
            Error = null;
            // Dans le try : un dossier refusé donne le message d'échec, pas une exception non gérée.
            Directory.CreateDirectory(folder);
            var specs = new List<PdfPageSpec>(Pages.Count);
            for (var index = 0; index < Pages.Count; index++)
            {
                var page = Pages[index];
                specs.Add(ToSpec(page, page.Runs));
            }

            await Task.Run(() => PdfDocumentWriter.Write(path, specs));
            _logger.LogEvt(LogLevel.Information, LogEvents.DocumentSave, LogCategories.Usage, "ok",
                "PDF enregistré : {Pages} page(s), {Bytes} octets, en {DurationMs} ms",
                specs.Count,
                new FileInfo(path).Length,
                clock.ElapsedMilliseconds);
            Status = "PDF enregistré. " + path;
        }
        catch (Exception exception)
        {
            _logger.LogEvt(LogLevel.Error, exception, LogEvents.DocumentSave, LogCategories.Usage, "echec",
                "Écriture du PDF impossible");
            Error = exception is InvalidOperationException ? exception.Message : "Impossible d'enregistrer le PDF.";
            Status = "Échec.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemovePage))]
    private void RemovePage()
    {
        if (SelectedPage is null)
        {
            return;
        }

        var page = SelectedPage;
        var index = Pages.IndexOf(page);
        Pages.Remove(page);
        TryDelete(page.JpegPath);
        _logger.LogEvt(LogLevel.Information, LogEvents.PageRemove, LogCategories.Usage, "ok",
            "Page {Index} retirée, {Remaining} restante(s)", index + 1, Pages.Count);
        SelectedPage = Pages.Count == 0 ? null : Pages[Math.Clamp(index, 0, Pages.Count - 1)];
        if (SelectedPage is null)
        {
            Preview = null;
        }

        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(ScanLabel));
        OnPropertyChanged(nameof(CanRecognizeText));
        SaveDocumentCommand.NotifyCanExecuteChanged();
        ClearDocumentCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSaveDocument))]
    private void ClearDocument()
    {
        _logger.LogEvt(LogLevel.Information, LogEvents.DocumentClear, LogCategories.Usage, "ok",
            "Nouveau document : {Pages} page(s) retirée(s)", Pages.Count);
        foreach (var page in Pages)
        {
            TryDelete(page.JpegPath);
        }

        Pages.Clear();
        SelectedPage = null;
        Preview = null;
        OcrSummary = "";
        DraftStore.Delete();
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(ScanLabel));
        OnPropertyChanged(nameof(CanRecognizeText));
        SaveDocumentCommand.NotifyCanExecuteChanged();
        ClearDocumentCommand.NotifyCanExecuteChanged();
        Status = "Document vidé.";
    }

    public void ApplyCrop(int x, int y, int width, int height)
    {
        if (SelectedPage is null)
        {
            return;
        }

        SelectedPage.CropX = x;
        SelectedPage.CropY = y;
        SelectedPage.CropWidth = width;
        SelectedPage.CropHeight = height;
    }

    public void ApplyTurn(int quarterTurns)
    {
        if (SelectedPage is null)
        {
            return;
        }

        SelectedPage.QuarterTurns = quarterTurns & 3;
        PublishRotation();
    }

    public void ApplyRotation(double degrees)
    {
        if (SelectedPage is null)
        {
            return;
        }

        SelectedPage.SkewDegrees = degrees;
        PublishRotation();
        // Pas de ligne ici : la roue appelle cette méthode à chaque mouvement de souris (jamais une ligne par tick).
        // L'angle final est journalisé une fois, au relâchement de la roue (ScanPage, LogEvents.PageEdit).
    }

    public string AngleText => RotationDegrees.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " °";

    [ObservableProperty]
    public partial double Zoom { get; set; } = 1;

    public string ZoomText => Math.Round(PageFrame.NormalizeZoom(Zoom) * 100d).ToString(System.Globalization.CultureInfo.CurrentCulture) + " %";

    partial void OnZoomChanged(double value)
    {
        OnPropertyChanged(nameof(ZoomText));
        if (_syncingZoom || SelectedPage is null)
        {
            return;
        }

        // Ici, seule la valeur venue du curseur Zoom passe (_syncingZoom écarte le changement de page et « Page entière »).
        // Le geste s'ouvre avant le premier pas : le brouillon n'est écrit qu'une fois, à la fin du geste.
        var timed = OpenZoomGesture();
        SelectedPage.Zoom = PageFrame.NormalizeZoom(value);
        SelectedPage.PinContentAnchor();
        _zoomPending = SelectedPage.Zoom;
        if (!timed)
        {
            // Hors du fil de l'interface (jamais depuis le curseur) : pas de minuteur possible, une ligne tout de suite.
            LogZoomEdit();
        }
    }

    /// <summary>
    /// Geste du curseur Zoom : il se ferme 500 ms après le dernier pas, avec une ligne INFO (valeur finale) et une seule
    /// écriture du brouillon — jamais une ligne ni une écriture par pas de 0,01. Faux si aucun minuteur n'est possible.
    /// </summary>
    private bool OpenZoomGesture()
    {
        if (_zoomLogTimer is null)
        {
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is null)
            {
                return false;
            }

            _zoomLogTimer = queue.CreateTimer();
            _zoomLogTimer.Interval = TimeSpan.FromMilliseconds(500);
            _zoomLogTimer.IsRepeating = false;
            _zoomLogTimer.Tick += (_, _) => CloseZoomGesture();
        }

        // Sans effet si le geste est déjà ouvert (pas après pas) : un seul geste jusqu'à la fermeture.
        BeginDraftGesture(DraftGesture.ZoomSlider);

        _zoomLogTimer.Stop();
        _zoomLogTimer.Start();
        return true;
    }

    private void CloseZoomGesture()
    {
        _zoomLogTimer?.Stop();
        if (!_draftGate.IsOpen(DraftGesture.ZoomSlider))
        {
            return;
        }

        try
        {
            LogZoomEdit();
        }
        finally
        {
            // Fermé même si la ligne de journal échoue : un geste resté ouvert retarderait toutes les écritures.
            EndDraftGesture(DraftGesture.ZoomSlider);
        }
    }

    private void LogZoomEdit()
    {
        _logger.LogEvt(LogLevel.Information, LogEvents.PageEdit, LogCategories.Usage, "zoom",
            "Zoom de l'image sur la page : {ZoomPercent} %", Math.Round(_zoomPending * 100d));
    }

    public void ApplyFrame(double x, double y, double width, double height)
    {
        SelectedPage?.SetFrame(x, y, width, height);
    }

    public void ApplyFrameTurn(int turns)
    {
        if (SelectedPage is null)
        {
            return;
        }

        SelectedPage.FrameTurns = turns & 3;
        SelectedPage.PinContentAnchor();
    }

    partial void OnRotationDegreesChanged(double value)
    {
        OnPropertyChanged(nameof(AngleText));
        if (_publishingRotation || SelectedPage is null || double.IsNaN(value) || double.IsInfinity(value))
        {
            return;
        }

        ApplyRotation(value);
    }

    private void PublishRotation()
    {
        _publishingRotation = true;
        RotationDegrees = SelectedPage?.SkewDegrees ?? 0;
        _publishingRotation = false;
    }

    [RelayCommand(CanExecute = nameof(CanRemovePage))]
    private void RotateLeft() => RotateSelection(-1);

    [RelayCommand(CanExecute = nameof(CanRemovePage))]
    private void RotateRight() => RotateSelection(1);

    private void RotateSelection(int delta)
    {
        if (SelectedPage is null)
        {
            return;
        }

        SelectedPage.QuarterTurns = (SelectedPage.QuarterTurns + delta) & 3;
        SelectedPage.FrameTurns = 0;
        PublishRotation();
        _logger.LogEvt(LogLevel.Information, LogEvents.PageEdit, LogCategories.Usage, "quart",
            "Quart de tour {Delta}, page au quart {Quarter}", delta, SelectedPage.QuarterTurns);
    }

    [RelayCommand(CanExecute = nameof(CanRemovePage))]
    private void ResetCrop()
    {
        if (SelectedPage is null)
        {
            return;
        }

        // Plusieurs propriétés changent : une seule écriture du brouillon, à la fin.
        BeginDraftGesture(DraftGesture.ResetCrop);
        try
        {
            SelectedPage.SetFrame(0, 0, 1, 1);
            SelectedPage.FrameTurns = 0;
            SelectedPage.ImageOffsetX = 0;
            SelectedPage.ImageOffsetY = 0;
            SelectedPage.MoveImage(0, 0);
            _syncingZoom = true;
            Zoom = 1;
            _syncingZoom = false;
            SelectedPage.Zoom = 1;
        }
        finally
        {
            EndDraftGesture(DraftGesture.ResetCrop);
        }

        Status = "Image replacée sur la page.";
        _logger.LogEvt(LogLevel.Information, LogEvents.PageEdit, LogCategories.Usage, "recadrage-zero",
            "Image replacée sur la page (cadre, zoom et décalage remis à zéro)");
    }

    [RelayCommand(CanExecute = nameof(CanRemovePage))]
    private async Task StraightenAsync()
    {
        var page = SelectedPage;
        if (page is null)
        {
            return;
        }

        try
        {
            Status = "Recherche du sens du texte…";
            _logger.LogEvt(LogLevel.Information, LogEvents.Straighten, LogCategories.Usage, "debut",
                "Redresser démarré (quart {Quarter}, inclinaison {Skew}°) — {File}",
                page.QuarterTurns & 3,
                page.SkewDegrees.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                Path.GetFileName(page.JpegPath));
            var suggestion = await PageDeskew.SuggestOrientationAsync(page.JpegPath);
            if (!ReferenceEquals(SelectedPage, page))
            {
                return;
            }

            if (suggestion is not { } orientation)
            {
                Status = "Sens du texte incertain : la page reste comme elle est. Les boutons 90° la tournent.";
                _logger.LogEvt(LogLevel.Information, LogEvents.Straighten, LogCategories.Usage, "incertain",
                    "Redresser sans effet, sens du texte incertain (quart {Quarter}, inclinaison {Skew}°)",
                    page.QuarterTurns & 3,
                    page.SkewDegrees.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                return;
            }

            var quarter = orientation.QuarterTurns & 3;
            var skew = Math.Abs(orientation.SkewDegrees) > PageSkew.MaxFineDegrees ? 0 : orientation.SkewDegrees;
            var landscape = (quarter & 1) == 1;
            if (quarter == (page.QuarterTurns & 3) && Math.Abs(skew - page.SkewDegrees) < PageSkew.PixelDegrees)
            {
                Status = "Le texte est déjà à l'endroit.";
                _logger.LogEvt(LogLevel.Information, LogEvents.Straighten, LogCategories.Usage, "inchange",
                    "Redresser inchangé (quart {Quarter}, inclinaison {Skew}°)", quarter, skew);
                return;
            }

            page.QuarterTurns = quarter;
            page.FrameTurns = 0;
            page.SkewDegrees = skew;
            PublishRotation();
            _logger.LogEvt(LogLevel.Information, LogEvents.Straighten, LogCategories.Usage, "ok",
                "Redresser appliqué ({Format}, quart {Quarter}, inclinaison {Skew}°)",
                landscape ? "paysage" : "portrait",
                quarter,
                skew.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            Status = landscape
                ? "Texte à l'endroit, page en paysage."
                : "Texte à l'endroit, page en portrait.";
        }
        catch (Exception exception)
        {
            _logger.LogEvt(LogLevel.Error, exception, LogEvents.Straighten, LogCategories.Usage, "echec",
                "Redressement impossible");
            Error = "Impossible de redresser cette page.";
        }
    }

    public async Task RecognizeDocumentAsync(IProgress<string> progress)
    {
        if (Pages.Count == 0)
        {
            return;
        }

        if (!PageOcr.LanguageReady())
        {
            _logger.LogEvt(LogLevel.Warning, LogEvents.Ocr, LogCategories.Ocr, "absent",
                "Reconnaissance impossible : français Tesseract introuvable");
            Warning = "Le français Tesseract est introuvable. Le PDF sera enregistré sans texte.";
            return;
        }

        Warning = null;
        using var critical = _critical.Begin("reconnaissance du texte en cours");
        var words = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Jamais le texte reconnu dans le journal : nombre de mots et durée seulement.
        _logger.LogEvt(LogLevel.Information, LogEvents.Ocr, LogCategories.Usage, "debut",
            "Reconnaissance du texte demandée : {Pages} page(s)", Pages.Count);
        try
        {
            for (var index = 0; index < Pages.Count; index++)
            {
                var page = Pages[index];
                progress.Report("Page " + (index + 1) + " sur " + Pages.Count + "…");
                _logger.LogEvt(LogLevel.Debug, LogEvents.Ocr, LogCategories.Ocr, "page",
                    "OCR demandé — page {Index}, {File}, quart {Quarter}, skew {Skew}°",
                    index + 1,
                    Path.GetFileName(page.JpegPath),
                    page.QuarterTurns,
                    page.SkewDegrees.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                var result = await PageOcr.RecognizeAsync(ToSpec(page, []));
                page.SetOcr(result);
                words += result.Boxes.Count;
                _logger.LogEvt(LogLevel.Debug, LogEvents.Ocr, LogCategories.Ocr, "page-ok",
                    "OCR page {Index} : {Count} mot(s)", index + 1, result.Boxes.Count);
            }

            _logger.LogEvt(LogLevel.Information, LogEvents.Ocr, LogCategories.Usage, "ok",
                "Reconnaissance terminée : {Words} mot(s) sur {Pages} page(s) en {DurationMs} ms",
                words,
                Pages.Count,
                clock.ElapsedMilliseconds);
            OcrSummary = words + (words > 1 ? " mots reconnus." : " mot reconnu.");
            Status = OcrSummary;
        }
        catch (Exception exception)
        {
            _logger.LogEvt(LogLevel.Error, exception, LogEvents.Ocr, LogCategories.Usage, "echec",
                "Reconnaissance du texte impossible après {DurationMs} ms", clock.ElapsedMilliseconds);
            Warning = exception is InvalidOperationException
                ? exception.Message
                : "La reconnaissance a échoué. Le détail est dans le journal.";
            OcrSummary = "";
        }
    }

    // Sélecteur de dossier sans exception vers l'appelant : un dossier refusé par Windows donne Failed (tests n° 23, D-2).
    private Task<FolderPick.Outcome> PickFolderAsync(string purpose) =>
        FolderPick.PickAsync(ShowFolderPickerAsync, _logger, purpose);

    private static async Task<string?> ShowFolderPickerAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private bool CanSaveDocument() => !IsBusy && Pages.Count > 0;

    private bool CanRemovePage() => !IsBusy && SelectedPage is not null;

    private void AddPage(ScanResult result)
    {
        var path = result.DisplayPath ?? result.FilePath;
        var picture = JpegPicture.Read(path);
        var page = new DocumentPage
        {
            JpegPath = path,
            PixelWidth = picture.Width,
            PixelHeight = picture.Height,
            DpiX = picture.DpiX ?? (result.FileDpi ?? result.RequestedDpiX),
            DpiY = picture.DpiY ?? (result.FileDpi ?? result.RequestedDpiY),
            Image = LoadPreview(path, 1400),
            Thumbnail = LoadPreview(path, 160),
            CropWidth = picture.Width,
            CropHeight = picture.Height,
        };
        Watch(page);
        Pages.Add(page);
        SelectedPage = page;
        PersistDraft();
        _ = OrientNewPageAsync(page);
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(ScanLabel));
        SaveDocumentCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRecognizeText));
        ClearDocumentCommand.NotifyCanExecuteChanged();
        RemovePageCommand.NotifyCanExecuteChanged();
    }

    private async Task OrientNewPageAsync(DocumentPage page)
    {
        try
        {
            _logger.LogEvt(LogLevel.Debug, LogEvents.PageOrient, LogCategories.Document, "debut",
                "Orientation auto — {File}", Path.GetFileName(page.JpegPath));
            var suggestion = await PageDeskew.SuggestOrientationAsync(page.JpegPath);
            if (!ReferenceEquals(SelectedPage, page))
            {
                return;
            }

            if (suggestion is not { } orientation)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.PageOrient, LogCategories.Document, "incertain",
                    "Orientation auto sans effet, sens du texte incertain : page laissée comme scannée");
                Status = "Sens du texte incertain : page laissée comme scannée. Les boutons 90° la tournent.";
                return;
            }

            var quarter = orientation.QuarterTurns & 3;
            var skew = Math.Abs(orientation.SkewDegrees) > PageSkew.MaxFineDegrees ? 0 : orientation.SkewDegrees;
            if (quarter == (page.QuarterTurns & 3) && Math.Abs(skew - page.SkewDegrees) < PageSkew.PixelDegrees)
            {
                _logger.LogEvt(LogLevel.Debug, LogEvents.PageOrient, LogCategories.Document, "inchange",
                    "Orientation auto inchangée (quart {Quarter}, inclinaison {Skew}°)", quarter, skew);
                return;
            }

            page.QuarterTurns = quarter;
            page.SkewDegrees = skew;
            PublishRotation();
            var landscape = (quarter & 1) == 1;
            _logger.LogEvt(LogLevel.Debug, LogEvents.PageOrient, LogCategories.Document, "ok",
                "Orientation auto appliquée — {Format}, quart {Quarter}, inclinaison {Skew}°",
                landscape ? "paysage" : "portrait",
                quarter,
                skew.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            Status = landscape
                ? "Page mise en paysage pour la lecture."
                : quarter == 0
                    ? "Page mise en portrait pour la lecture."
                    : "Page tournée de " + (quarter * 90) + "° pour la lecture.";
        }
        catch (Exception exception)
        {
            _logger.LogEvt(LogLevel.Warning, exception, LogEvents.PageOrient, LogCategories.Document, "echec",
                "Orientation automatique ignorée");
        }
    }

    private static PdfPageSpec ToSpec(DocumentPage page, IReadOnlyList<PdfTextRun> text)
    {
        return new PdfPageSpec
        {
            JpegPath = page.JpegPath,
            CropX = page.CropX,
            CropY = page.CropY,
            CropWidth = page.CropWidth,
            CropHeight = page.CropHeight,
            QuarterTurns = page.QuarterTurns,
            SkewDegrees = page.SkewDegrees,
            FrameX = page.FrameX,
            FrameY = page.FrameY,
            FrameWidth = page.FrameWidth,
            FrameHeight = page.FrameHeight,
            Zoom = page.Zoom,
            FrameTurns = page.FrameTurns,
            AnchorX = page.AnchorX,
            AnchorY = page.AnchorY,
            ImageOffsetX = page.ImageOffsetX,
            ImageOffsetY = page.ImageOffsetY,
            FallbackDpiX = page.DpiX,
            FallbackDpiY = page.DpiY,
            Text = text,
        };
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
            // Méthode statique : journal du module par AppLog. Le fichier reste ; la suite continue.
            AppLog.For(nameof(ScanViewModel)).Evt(LogEvents.PageRemove, LogCategories.Document, "fichier-garde")
                .Warning(exception, "Fichier de page impossible à supprimer");
        }
    }

    partial void OnSelectedColorChanged(NamedValue? value)
    {
        if (_applyingSource || value is null || SelectedSource is null)
        {
            return;
        }

        _logger.LogEvt(LogLevel.Information, LogEvents.ScanSetting, LogCategories.Usage, "couleur",
            "Mode couleur choisi : {ColorMode}", value.Value);
        _settings.Update(s => s.LastColorMode = value.Value);
        BindResolution(SelectedSource, useOpticalDefault: false);
    }

    partial void OnSelectedDepthChanged(NamedValue? value)
    {
        // Même garde que la couleur : le chargement des capacités d'une source n'écrit pas cette ligne.
        if (_applyingSource || value is null || SelectedSource is null)
        {
            return;
        }

        _logger.LogEvt(LogLevel.Information, LogEvents.ScanSetting, LogCategories.Usage, "profondeur",
            "Profondeur choisie : {BitDepth} bits", value.Value);
    }

    private void BindResolution(ScanSourceCapabilities source, bool useOpticalDefault)
    {
        var horizontal = ActiveHorizontal(source);
        var vertical = ActiveVertical(source);
        // Dès ici : la NumberBox ramène sa valeur dans les nouvelles bornes et la renvoie. Ce n'est pas un choix de
        // l'utilisateur, elle ne doit pas remplacer la résolution qu'il a mémorisée.
        _suppressDpiSync = true;
        ResolutionChoices = horizontal.Values ?? [];
        UseResolutionList = ResolutionChoices.Count > 0;
        MinimumDpi = horizontal.Minimum;
        MaximumDpi = Math.Max(1, horizontal.Maximum);
        StepDpi = Math.Max(1, horizontal.Step);
        OnPropertyChanged(nameof(ResolutionChoices));

        var dpiX = useOpticalDefault ? SuggestDpi(horizontal, source.OpticalX) : horizontal.Snap(_dpiX);
        var dpiY = useOpticalDefault ? SuggestDpi(vertical, source.OpticalY) : vertical.Snap(_dpiY);
        SelectedDpi = dpiX;
        _suppressDpiSync = false;
        ApplyPair(source, dpiX, dpiY);
        UpdateSummaries(source);
        OnPropertyChanged(nameof(DpiBox));
    }

    private ResolutionAxis ActiveHorizontal(ScanSourceCapabilities source)
    {
        return SelectedColor?.Value == 2 && source.GrayscaleHorizontal is { } axis
            ? axis
            : source.Horizontal;
    }

    private ResolutionAxis ActiveVertical(ScanSourceCapabilities source)
    {
        return SelectedColor?.Value == 2 && source.GrayscaleVertical is { } axis
            ? axis
            : source.Vertical;
    }

    private void ApplyPair(ScanSourceCapabilities source, int dpiX, int dpiY)
    {
        _dpiX = ActiveHorizontal(source).Snap(dpiX);
        _dpiY = ActiveVertical(source).Snap(dpiY);
    }

    private static int SuggestDpi(ResolutionAxis axis, int? optical)
    {
        if (optical is int value && value > 0)
        {
            return axis.Snap(value);
        }

        return axis.Maximum;
    }

    private void UpdateSummaries(ScanSourceCapabilities source)
    {
        ResolutionSummary = _dpiX + " × " + _dpiY + " dpi";
        OpticalSummary = source.OpticalX is int x && source.OpticalY is int y && x > 0 && y > 0
            ? "Optique : " + x + " × " + y + " dpi"
            : "";
    }

    private static ImageSource LoadPreview(string path, int decodeWidth)
    {
        var bitmap = new BitmapImage();
        // L'affichage est borné. Le fichier sur le disque n'est pas réduit.
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.UriSource = new Uri(path);
        return bitmap;
    }

    /// <summary>Avertissement « voie haute résolution muette » : posé quand Windows a dû remplacer le port, retiré au retour.</summary>
    private void ShowOutage(ScanOutage? outage)
    {
        if (outage is not null)
        {
            _outage = outage;
            Warning = outage.Message;
        }
        else if (_outage is { ListKept: true })
        {
            _outage = null;
            Warning = null;
        }
    }

    /// <summary>Page reçue mais refusée par le document : son fichier ne reste pas sur le disque, sauf si une page le cite.</summary>
    private void DeleteUnusedPage(ScanResult result)
    {
        foreach (var path in new[] { result.FilePath, result.DisplayPath })
        {
            if (path is not null && !Pages.Any(page => string.Equals(page.JpegPath, path, StringComparison.OrdinalIgnoreCase)))
            {
                TryDelete(path);
            }
        }
    }

    private static long FileLength(string? path)
    {
        var file = path is null ? null : new FileInfo(path);
        return file is { Exists: true } ? file.Length : 0;
    }

    private static string Describe(ScanResult result)
    {
        var header = result.FileDpi is int dpi
            ? "En-tête du fichier : " + dpi + " dpi."
            : "L'en-tête du fichier ne répète pas le dpi (demandé " + result.RequestedDpiX + " × " + result.RequestedDpiY + ").";
        return "Scan enregistré. " + header + " " + result.FilePath;
    }

    private void LoadDraft()
    {
        _loadingDraft = true;
        var drafts = DraftStore.Load(out var corrected);
        foreach (var draft in drafts)
        {
            var path = Path.Combine(AppPaths.Document, draft.File);
            var page = new DocumentPage
            {
                JpegPath = path,
                PixelWidth = Math.Max(1, draft.PixelWidth),
                PixelHeight = Math.Max(1, draft.PixelHeight),
                DpiX = draft.DpiX,
                DpiY = draft.DpiY,
                Image = LoadPreview(path, 1400),
                Thumbnail = LoadPreview(path, 160),
                CropX = draft.CropX,
                CropY = draft.CropY,
                CropWidth = draft.CropWidth > 0 ? draft.CropWidth : Math.Max(1, draft.PixelWidth),
                CropHeight = draft.CropHeight > 0 ? draft.CropHeight : Math.Max(1, draft.PixelHeight),
                QuarterTurns = draft.QuarterTurns,
                SkewDegrees = draft.SkewDegrees,
                FrameX = draft.FrameX,
                FrameY = draft.FrameY,
                FrameWidth = draft.FrameWidth > 0 ? draft.FrameWidth : 1,
                FrameHeight = draft.FrameHeight > 0 ? draft.FrameHeight : 1,
                Zoom = draft.Zoom < 0.05 ? 1 : draft.Zoom,
                FrameTurns = draft.FrameTurns,
                AnchorX = draft.AnchorX ?? double.NaN,
                AnchorY = draft.AnchorY ?? double.NaN,
                ImageOffsetX = draft.ImageOffsetX,
                ImageOffsetY = draft.ImageOffsetY,
            };
            if (double.IsNaN(page.AnchorX) || double.IsNaN(page.AnchorY))
            {
                page.PinContentAnchor();
            }
            Watch(page);
            Pages.Add(page);
        }

        SelectedPage = Pages.FirstOrDefault();
        if (Pages.Count > 0)
        {
            OnPropertyChanged(nameof(HasDocument));
            OnPropertyChanged(nameof(CanRecognizeText));
            OnPropertyChanged(nameof(ScanLabel));
            Status = Pages.Count + " page(s) reprises. Pose la suivante ou enregistre le PDF.";
        }

        _loadingDraft = false;

        // Valeurs corrigées au chargement : le brouillon corrigé est réécrit une fois, par le chemin d'écriture normal,
        // pour que le WARN `corrige` ne revienne pas à chaque lancement (revue n° 15, R-1).
        // Échec d'écriture : WARN `echec` et message à l'utilisateur dans PersistDraft, sans arrêt au démarrage.
        if (corrected)
        {
            PersistDraft();
        }
    }

    /// <summary>
    /// Ouvre un geste : les changements du brouillon sont notés, écrits une seule fois à la fin. Un geste déjà ouvert
    /// n'est pas compté une seconde fois (deux contacts sur la roue) : une seule fermeture suffit toujours.
    /// </summary>
    public void BeginDraftGesture(DraftGesture gesture) => _draftGate.Begin(gesture);

    /// <summary>Ferme un geste (sans effet s'il n'est pas ouvert) ; le dernier fermé écrit le brouillon s'il a changé.</summary>
    public void EndDraftGesture(DraftGesture gesture)
    {
        if (_draftGate.End(gesture))
        {
            PersistDraft();
        }
    }

    /// <summary>
    /// Glisser d'une vignette : la liste retire puis réinsère la page (deux changements, ~10 ms d'écart).
    /// L'état intermédiaire (une page de moins) n'est jamais écrit ; le brouillon l'est une fois, au lâcher.
    /// </summary>
    public void BeginPageReorder()
    {
        if (!_draftGate.Begin(DraftGesture.PageReorder))
        {
            return;
        }

        _reorderSnapshot = Pages.ToList();
    }

    public void EndPageReorder()
    {
        _reorderSnapshot = null;
        EndDraftGesture(DraftGesture.PageReorder);
    }

    /// <summary>
    /// Fermeture de l'app : ferme le geste du curseur Zoom en attente (ligne INFO et écriture) puis écrit le brouillon
    /// s'il reste un changement non écrit. Pendant le glisser d'une vignette, la liste peut être dans son état
    /// intermédiaire (une page de moins) : on écrit les pages d'avant le glisser, dans leur ordre d'avant, avec leurs
    /// réglages actuels — un changement antérieur encore différé (geste du Zoom fermé pendant le glisser) n'est pas perdu.
    /// </summary>
    public void FlushDraft()
    {
        // Fermeture : un échec d'écriture est journalisé, sans message dans une fenêtre qui se ferme.
        _closing = true;
        CloseZoomGesture();
        if (!_draftGate.IsDirty)
        {
            return;
        }

        if (_draftGate.IsOpen(DraftGesture.PageReorder) && _reorderSnapshot is { } before)
        {
            AppLog.For(nameof(ScanViewModel)).Evt(LogEvents.Draft, LogCategories.Document, "garde")
                .Debug("Brouillon écrit à la fermeture pendant le glisser d'une page : ordre d'avant le glisser, {Count} page(s)",
                    before.Count);
            PersistDraft(before);
            return;
        }

        PersistDraft();
    }

    private void PersistOrDefer()
    {
        if (_loadingDraft)
        {
            return;
        }

        if (_draftGate.NoteChange())
        {
            PersistDraft();
        }
    }

    private void PersistDraft() => PersistDraft(Pages);

    private void PersistDraft(IEnumerable<DocumentPage> pages)
    {
        if (_loadingDraft)
        {
            return;
        }

        _draftGate.MarkWritten();
        try
        {
            SaveDraft(pages);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // session.json refusé (lecture seule, disque plein, verrou) : jamais une exception UI muette (tests n° 8, R-1).
            // Le changement reste en attente : réessayé au prochain geste et à la fermeture.
            _draftGate.MarkFailed();
            AppLog.For(nameof(ScanViewModel)).Evt(LogEvents.Draft, LogCategories.Document, "echec")
                .Warning(exception, "Brouillon impossible à écrire, nouvel essai au prochain changement");
            if (!_closing)
            {
                DraftWarning = DraftWriteFailedMessage;
            }

            return;
        }

        if (DraftWarning is not null && !_closing)
        {
            // L'écriture repasse : le message d'échec n'est plus vrai.
            DraftWarning = null;
        }
    }

    private static void SaveDraft(IEnumerable<DocumentPage> pages)
    {
        DraftStore.Save(pages.Select(page => new DraftPage
        {
            File = Path.GetFileName(page.JpegPath),
            PixelWidth = page.PixelWidth,
            PixelHeight = page.PixelHeight,
            DpiX = page.DpiX,
            DpiY = page.DpiY,
            CropX = page.CropX,
            CropY = page.CropY,
            CropWidth = page.CropWidth,
            CropHeight = page.CropHeight,
            QuarterTurns = page.QuarterTurns,
            SkewDegrees = page.SkewDegrees,
            FrameX = page.FrameX,
            FrameY = page.FrameY,
            FrameWidth = page.FrameWidth,
            FrameHeight = page.FrameHeight,
            Zoom = page.Zoom,
            FrameTurns = page.FrameTurns,
            AnchorX = double.IsNaN(page.AnchorX) ? null : page.AnchorX,
            AnchorY = double.IsNaN(page.AnchorY) ? null : page.AnchorY,
            ImageOffsetX = page.ImageOffsetX,
            ImageOffsetY = page.ImageOffsetY,
        }).ToList());
    }

    private void Watch(DocumentPage page)
    {
        page.PropertyChanged += (_, args) =>
        {
            if (_loadingDraft)
            {
                return;
            }

            if (args.PropertyName is nameof(DocumentPage.CropX) or nameof(DocumentPage.CropY)
                or nameof(DocumentPage.CropWidth) or nameof(DocumentPage.CropHeight)
                or nameof(DocumentPage.QuarterTurns) or nameof(DocumentPage.SkewDegrees)
                or nameof(DocumentPage.FrameX) or nameof(DocumentPage.FrameTurns)
                or nameof(DocumentPage.Zoom) or nameof(DocumentPage.ImageOffsetX))
            {
                page.SetOcr(null);
                if (ReferenceEquals(page, SelectedPage))
                {
                    OcrSummary = "";
                }

                // Pendant un geste (roue, glisser, curseur Zoom) : noté, écrit une fois à la fin du geste.
                PersistOrDefer();
            }
        };
    }
}
