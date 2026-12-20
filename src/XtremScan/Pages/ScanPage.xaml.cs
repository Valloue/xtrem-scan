using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Navigation;
using Serilog;
using Windows.Foundation;
using Xtrem.Logging;
using XtremScan.Scanning;
using XtremScan.Services;
using XtremScan.ViewModels;
using Path = System.IO.Path;

namespace XtremScan.Pages;

public sealed partial class ScanPage : Page
{
    private enum DragMode
    {
        None,
        Draw,
        Move,
        Rotate,
        Resize,
    }

    private bool _updatingResolution;
    private bool _zoomReady;
    private DocumentPage? _hooked;
    private DragMode _mode;
    private double _displayScale = 1;
    private bool _wheelDrag;
    private uint _wheelPointerId;
    private uint _stagePointerId;
    private double _wheelStartX;
    private double _wheelStartAngle;
    private bool _panView;
    private double _panX;
    private double _panY;
    private double _panOffsetX;
    private double _panOffsetY;
    private int _previewGeneration;
    private byte[]? _decodedPixels;
    private int _decodedWidth;
    private int _decodedHeight;
    private string? _decodedPath;
    private double _viewX;
    private double _viewY;
    private double _viewZoom = 1;
    // Centre de la vue de l'aperçu zoomé, en fraction du contenu (0..1) : gardé quand la fenêtre change de taille (tests n° 12, N-1).
    private double? _viewCenterX;
    private double? _viewCenterY;
    private bool _viewRestorePending;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _zoomLogTimer;
    private int _zoomSteps;
    private DocumentPage? _dragPage;
    private int _dragFrom = -1;
    // Dernier état journalisé des surlignages : une ligne quand il change, jamais une par cran de zoom ou d'angle.
    private (DocumentPage Page, bool Changes, bool Full, int Words)? _loggedWords;

    private static readonly ILogger Log = AppLog.For(nameof(ScanPage));

    public ScanPage()
    {
        ViewModel = App.Services.GetRequiredService<ScanViewModel>();
        InitializeComponent();
        Log.Evt(LogEvents.Navigate, LogCategories.Ui, "init").Debug("ScanPage initialisée");
        Unloaded += (_, _) => CloseOpenGestures();
        // Retour depuis Réglages ou À propos : la page est neuve, aucune notification ne vient. Au chargement, la liste est
        // remplie et peut recevoir la résolution en cours (T-SCAN-RESOLUTION-NAV).
        Loaded += (_, _) => ShowResolution(ViewModel.SelectedDpi);
        ViewModel.PropertyChanged += (_, args) =>
        {
            // DpiBox est notifié en dernier : la liste vient d'être remplacée et a perdu sa sélection, on la remet.
            if (args.PropertyName is nameof(ScanViewModel.SelectedDpi) or nameof(ScanViewModel.ResolutionChoices)
                or nameof(ScanViewModel.DpiBox))
            {
                ShowResolution(ViewModel.SelectedDpi);
            }

            if (args.PropertyName is nameof(ScanViewModel.SelectedPage) or nameof(ScanViewModel.HasDocument))
            {
                Hook(ViewModel.SelectedPage);
            }

            if (args.PropertyName is nameof(ScanViewModel.RotationDegrees) or nameof(ScanViewModel.AngleText))
            {
                DrawWheel();
            }
        };
    }

    public ScanViewModel ViewModel { get; }

    private void ResolutionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingResolution || ResolutionList.SelectedItem is not int dpi)
        {
            return;
        }

        ViewModel.SelectedDpi = dpi;
    }

    private void ResolutionBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updatingResolution || ViewModel.SelectedSource is null || double.IsNaN(args.NewValue))
        {
            return;
        }

        ViewModel.SelectedDpi = (int)Math.Round(args.NewValue);
    }

    private void ShowResolution(int dpi)
    {
        _updatingResolution = true;
        if (ViewModel.ResolutionChoices.Contains(dpi))
        {
            ResolutionList.SelectedItem = dpi;
        }

        if (Math.Abs(ResolutionBox.Value - dpi) > 0.1)
        {
            ResolutionBox.Value = dpi;
        }

        _updatingResolution = false;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Log.Evt(LogEvents.Navigate, LogCategories.Ui, "ok").Debug("ScanPage navigation — appareils {Count}", ViewModel.Devices.Count);
        if (ViewModel.Devices.Count == 0)
        {
            await ViewModel.InitializeAsync();
        }

        Hook(ViewModel.SelectedPage);
        _zoomReady = true;
    }

    private void Hook(DocumentPage? page)
    {
        if (_hooked is not null)
        {
            _hooked.PropertyChanged -= Page_PropertyChanged;
        }

        _hooked = page;
        if (page is not null)
        {
            page.PropertyChanged += Page_PropertyChanged;
        }

        _ = ShowPageAsync();
        _viewZoom = 1;
        _viewCenterX = null;
        _viewCenterY = null;
        LayoutView();
    }

    private void Page_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentPage.QuarterTurns) or nameof(DocumentPage.SkewDegrees))
        {
            PlaceCrop();
            DrawWheel();
            return;
        }

        if (e.PropertyName is nameof(DocumentPage.FrameX) or nameof(DocumentPage.FrameTurns) or nameof(DocumentPage.Zoom)
            or nameof(DocumentPage.ImageOffsetX))
        {
            PlaceCrop();
        }

        if (e.PropertyName == nameof(DocumentPage.WordCount))
        {
            PlaceCrop();
            return;
        }

        if (e.PropertyName is nameof(DocumentPage.CropX) or nameof(DocumentPage.CropY)
            or nameof(DocumentPage.CropWidth) or nameof(DocumentPage.CropHeight))
        {
            PlaceCrop();
        }
    }

    /// <summary>
    /// Colonne de droite (tests n° 10, D-3) : l'aperçu prend la hauteur visible moins le reste de la colonne, jamais moins
    /// de 240 ; s'il n'y a pas la place, la colonne défile. La hauteur visible ne dépend que de la fenêtre, jamais du contenu
    /// de la colonne : pas de rétroaction (tests n° 11, D-1, <see cref="Controls.PreviewColumnPanel"/>).
    /// </summary>
    private void RightColumn_SizeChanged(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs e)
    {
        RightContent.ViewportHeight = e.NewSize.Height;
    }

    private void Stage_SizeChanged(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs e)
    {
        Canvas.SetLeft(RotateHandle, Math.Max(0, (Stage.ActualWidth - RotateHandle.Width) / 2));
        Canvas.SetTop(RotateHandle, 6);
        LayoutView();
    }

    /// <summary>Ctrl et la molette agrandissent toute la page. La molette seule fait défiler.</summary>
    private void PageView_Wheel(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel.SelectedPage is null || !e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control))
        {
            return;
        }

        var delta = e.GetCurrentPoint(PageView).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        var pointer = e.GetCurrentPoint(PageView).Position;
        // Un cran = 120 : une molette rapide (crans groupés) ou haute résolution compte selon la taille du delta (tests n° 12, R-4).
        var notches = delta / 120.0;
        var next = Math.Clamp(_viewZoom * Math.Pow(1.12, notches), 0.5, 6);
        if (Math.Abs(next - _viewZoom) < 0.001)
        {
            e.Handled = true;
            return;
        }

        var oldWidth = Math.Max(1, PageBox.Width);
        var oldHeight = Math.Max(1, PageBox.Height);
        var contentX = PageView.HorizontalOffset + pointer.X;
        var contentY = PageView.VerticalOffset + pointer.Y;
        var boxLeft = Math.Max(0, (PageHost.Width - oldWidth) / 2);
        var boxTop = Math.Max(0, (PageHost.Height - oldHeight) / 2);
        var relX = Math.Clamp((contentX - boxLeft) / oldWidth, 0, 1);
        var relY = Math.Clamp((contentY - boxTop) / oldHeight, 0, 1);
        _viewZoom = next;
        LayoutView(keepCenter: false);
        var newLeft = Math.Max(0, (PageHost.Width - PageBox.Width) / 2);
        var newTop = Math.Max(0, (PageHost.Height - PageBox.Height) / 2);
        PageView.ChangeView(newLeft + (relX * PageBox.Width) - pointer.X, newTop + (relY * PageBox.Height) - pointer.Y, null, true);
        NoteZoomStep(Math.Max(1, (int)Math.Round(Math.Abs(notches))));
        e.Handled = true;
    }

    /// <summary>
    /// Une ligne DEBUG par geste de zoom (après 500 ms sans cran), avec le nombre de crans :
    /// jamais une ligne par cran de molette.
    /// </summary>
    private void NoteZoomStep(int steps)
    {
        _zoomSteps += steps;
        if (_zoomLogTimer is null)
        {
            _zoomLogTimer = DispatcherQueue.CreateTimer();
            _zoomLogTimer.Interval = TimeSpan.FromMilliseconds(500);
            _zoomLogTimer.IsRepeating = false;
            _zoomLogTimer.Tick += (_, _) =>
            {
                Log.Evt(LogEvents.ViewZoom, LogCategories.Ui, "zoom").Debug(
                    "Aperçu zoom {Zoom} ({Steps} cran(s))",
                    _viewZoom.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                    _zoomSteps);
                _zoomSteps = 0;
            };
        }

        _zoomLogTimer.Stop();
        _zoomLogTimer.Start();
    }

    /// <summary>Tant que le clic molette est maintenu, toute la page suit la souris. Au relâchement, ça s'arrête.</summary>
    private void PageView_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel.SelectedPage is null || !e.GetCurrentPoint(PageHost).Properties.IsMiddleButtonPressed)
        {
            return;
        }

        var point = e.GetCurrentPoint(PageView).Position;
        _panView = true;
        _panX = point.X;
        _panY = point.Y;
        _panOffsetX = PageView.HorizontalOffset;
        _panOffsetY = PageView.VerticalOffset;
        PageHost.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void PageView_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panView)
        {
            return;
        }

        if (!e.GetCurrentPoint(PageHost).Properties.IsMiddleButtonPressed)
        {
            StopPan(e);
            return;
        }

        var point = e.GetCurrentPoint(PageView).Position;
        PageView.ChangeView(
            _panOffsetX - (point.X - _panX),
            _panOffsetY - (point.Y - _panY),
            null,
            true);
        e.Handled = true;
    }

    private void PageView_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_panView)
        {
            return;
        }

        StopPan(e);
    }

    private void StopPan(PointerRoutedEventArgs e)
    {
        _panView = false;
        PageHost.ReleasePointerCapture(e.Pointer);
        Log.Evt(LogEvents.ViewZoom, LogCategories.Ui, "deplacement").Debug(
            "Aperçu déplacé, défilement {X},{Y}",
            PageView.HorizontalOffset.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
            PageView.VerticalOffset.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
        e.Handled = true;
    }

    /// <summary>
    /// Taille du contenu de l'aperçu d'après la taille visible et le zoom. Avec <paramref name="keepCenter"/>, le centre
    /// de la vue reste au même endroit de la page (redimensionnement de la fenêtre, tests n° 12, N-1) ; Ctrl + molette
    /// place la vue lui-même, sous le pointeur.
    /// </summary>
    private void LayoutView(bool keepCenter = true)
    {
        var viewportWidth = Stage.ActualWidth;
        var viewportHeight = Stage.ActualHeight;
        if (viewportWidth < 1 || viewportHeight < 1)
        {
            return;
        }

        var contentWidth = viewportWidth * _viewZoom;
        var contentHeight = viewportHeight * _viewZoom;
        PageHost.Width = Math.Max(viewportWidth, contentWidth);
        PageHost.Height = Math.Max(viewportHeight, contentHeight);
        // La marge est prise sur la feuille : sans cela WinUI coupe ce qui dépasse de la case. L'aperçu ne montrait que 93 %
        // de la hauteur de l'A4, et il fallait réduire l'image à 93 % pour la voir entière (0.12.2).
        var margin = PageBox.Margin;
        PageBox.Width = Math.Max(1, contentWidth - margin.Left - margin.Right);
        PageBox.Height = Math.Max(1, contentHeight - margin.Top - margin.Bottom);
        if (keepCenter && _viewZoom > 1 && (_viewCenterX is not null || _viewCenterY is not null))
        {
            // Après la mise en page : tant que l'étendue n'a pas suivi, ChangeView ramène le décalage dans l'ancienne limite
            // (à l'agrandissement, retour à 0 % malgré le centre gardé). Les valeurs de passage sont ignorées d'ici là.
            var zoom = _viewZoom;
            var centerX = _viewCenterX;
            var centerY = _viewCenterY;
            _viewRestorePending = DispatcherQueue.TryEnqueue(() => RestoreViewCenter(zoom, centerX, centerY));
        }
    }

    private void RestoreViewCenter(double zoom, double? centerX, double? centerY)
    {
        _viewRestorePending = false;
        if (Math.Abs(zoom - _viewZoom) > 0.001)
        {
            // Ctrl + molette ou changement de page entre-temps : la vue a déjà sa place.
            return;
        }

        PageView.UpdateLayout();
        double? x = centerX is { } cx ? Math.Max(0, (cx * PageView.ExtentWidth) - (PageView.ViewportWidth / 2)) : null;
        double? y = centerY is { } cy ? Math.Max(0, (cy * PageView.ExtentHeight) - (PageView.ViewportHeight / 2)) : null;
        PageView.ChangeView(x, y, null, true);
    }

    /// <summary>
    /// Retient le centre de la vue (fraction du contenu) quand l'aperçu est dans un état stable : étendue = taille posée
    /// par <see cref="LayoutView"/>, vue = taille visible, et contenu plus grand que la vue. Pendant un redimensionnement,
    /// le ScrollViewer ramène son décalage dans la nouvelle limite (fenêtre très étroite, tests n° 12, N-1) : ces valeurs
    /// de passage ne sont pas retenues, et le centre d'avant est rétabli par <see cref="LayoutView"/>.
    /// </summary>
    private void PageView_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_viewZoom <= 1 || _viewRestorePending)
        {
            return;
        }

        var stable = Math.Abs(PageView.ViewportWidth - Stage.ActualWidth) < 1
            && Math.Abs(PageView.ViewportHeight - Stage.ActualHeight) < 1;
        if (!stable)
        {
            return;
        }

        if (Math.Abs(PageView.ExtentWidth - PageHost.Width) < 1 && PageView.ExtentWidth > PageView.ViewportWidth + 1)
        {
            _viewCenterX = (PageView.HorizontalOffset + (PageView.ViewportWidth / 2)) / PageView.ExtentWidth;
        }

        if (Math.Abs(PageView.ExtentHeight - PageHost.Height) < 1 && PageView.ExtentHeight > PageView.ViewportHeight + 1)
        {
            _viewCenterY = (PageView.VerticalOffset + (PageView.ViewportHeight / 2)) / PageView.ExtentHeight;
        }
    }

    private void Wheel_SizeChanged(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs e)
    {
        DrawWheel();
    }

    private void Wheel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Un seul geste à la fois : un second contact (deux doigts, stylet + doigt) pendant le geste est ignoré,
        // sans rouvrir le geste du brouillon (revue n° 14, D-1).
        if (_wheelDrag || ViewModel.SelectedPage is null || ViewModel.IsBusy)
        {
            return;
        }

        // Sans capture, le relâchement hors de la roue n'arriverait jamais ici : aucun geste n'est ouvert.
        if (!AngleWheel.CapturePointer(e.Pointer))
        {
            return;
        }

        _wheelDrag = true;
        _wheelPointerId = e.Pointer.PointerId;
        _wheelStartX = e.GetCurrentPoint(AngleWheel).Position.X;
        _wheelStartAngle = ViewModel.RotationDegrees;
        // Brouillon écrit une fois, au relâchement (pas à chaque mouvement de la roue).
        ViewModel.BeginDraftGesture(DraftGesture.Wheel);
    }

    private void Wheel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_wheelDrag || e.Pointer.PointerId != _wheelPointerId)
        {
            return;
        }

        var delta = _wheelStartX - e.GetCurrentPoint(AngleWheel).Position.X;
        ViewModel.ApplyRotation(_wheelStartAngle + (delta / 8d));
    }

    private void Wheel_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        // Seul le contact qui a ouvert le geste le ferme (relâchement, annulation ou perte de sa capture).
        if (!_wheelDrag || e.Pointer.PointerId != _wheelPointerId)
        {
            return;
        }

        _wheelDrag = false;
        try
        {
            AngleWheel.ReleasePointerCapture(e.Pointer);
            // Une ligne par geste de roue, au relâchement ou à la perte de la capture (Alt+Tab),
            // jamais une par mouvement de souris. _wheelDrag déjà à false : pas de seconde ligne.
            // Clic sans mouvement (angle inchangé) : DEBUG, une action qui ne change rien n'est pas une ligne INFO
            // (tests n° 6, R-3).
            var unchanged = ViewModel.RotationDegrees.Equals(_wheelStartAngle);
            Log.Evt(LogEvents.PageEdit, LogCategories.Usage, "angle").Write(
                unchanged ? Serilog.Events.LogEventLevel.Debug : Serilog.Events.LogEventLevel.Information,
                "Angle image {Degrees}°, format inchangé",
                ViewModel.RotationDegrees.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            // Fermé quoi qu'il arrive : un geste resté ouvert retarderait toutes les écritures du brouillon.
            ViewModel.EndDraftGesture(DraftGesture.Wheel);
        }
    }

    /// <summary>
    /// Page quittée pendant un geste (navigation, fermeture) : les gestes de la page sont fermés, le brouillon écrit
    /// s'il attendait. Sans effet si aucun geste n'est ouvert.
    /// </summary>
    private void CloseOpenGestures()
    {
        _wheelDrag = false;
        _mode = DragMode.None;
        ViewModel.EndDraftGesture(DraftGesture.Wheel);
        ViewModel.EndDraftGesture(DraftGesture.ImageDrag);
        ViewModel.EndPageReorder();
    }

    private void DrawWheel()
    {
        AngleWheel.Children.Clear();
        var width = AngleWheel.ActualWidth;
        if (width < 40)
        {
            return;
        }

        var angle = ViewModel.SelectedPage?.SkewDegrees ?? ViewModel.RotationDegrees;
        const double pixelsPerDegree = 8d;
        var center = width / 2d;
        var span = (width / 2d / pixelsPerDegree) + 1d;
        var from = (int)Math.Floor(angle - span);
        var to = (int)Math.Ceiling(angle + span);
        var tick = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 255, 255, 255));
        for (var degree = from; degree <= to; degree++)
        {
            var x = center + ((degree - angle) * pixelsPerDegree);
            if (x < 0 || x > width)
            {
                continue;
            }

            var major = degree % 10 == 0;
            var mid = degree % 5 == 0;
            var height = major ? 28d : mid ? 18d : 9d;
            AngleWheel.Children.Add(new Line
            {
                X1 = x,
                X2 = x,
                Y1 = 42 - height,
                Y2 = 42,
                Stroke = tick,
                StrokeThickness = major ? 1.6 : 1,
            });
        }

        AngleWheel.Children.Add(new Line
        {
            X1 = center,
            X2 = center,
            Y1 = 2,
            Y2 = 44,
            Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 117, 31)),
            StrokeThickness = 2,
        });
    }

    private async Task ShowPageAsync()
    {
        var page = ViewModel.SelectedPage;
        if (page is null || page.PixelWidth < 1 || page.PixelHeight < 1)
        {
            return;
        }

        Log.Evt(LogEvents.PageDisplay, LogCategories.Ui, "affichage").Debug("Affichage page {File} {W}x{H}", Path.GetFileName(page.JpegPath), page.PixelWidth, page.PixelHeight);
        Log.Evt(LogEvents.PageDisplay, LogCategories.Ui, "etat").Debug(
            "État page {File} : quart {Quarter}, skew {Skew}°, zoom {Zoom}, quart sélection {FrameTurns}, cadre plein {Full}",
            Path.GetFileName(page.JpegPath),
            page.QuarterTurns,
            page.SkewDegrees.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            page.Zoom.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            page.FrameTurns,
            page.IsFullFrame);

        var generation = ++_previewGeneration;
        PlaceCrop();
        try
        {
            if (_decodedPath != page.JpegPath || _decodedPixels is null)
            {
                var decoded = await PagePreview.DecodeAsync(page.JpegPath, page.PixelWidth, page.PixelHeight);
                if (generation != _previewGeneration || !ReferenceEquals(ViewModel.SelectedPage, page))
                {
                    return;
                }

                _decodedPixels = decoded.Pixels;
                _decodedWidth = decoded.Width;
                _decodedHeight = decoded.Height;
                _decodedPath = page.JpegPath;
            }

            var pixels = _decodedPixels;
            var decodedWidth = _decodedWidth;
            var decodedHeight = _decodedHeight;
            if (generation != _previewGeneration || !ReferenceEquals(ViewModel.SelectedPage, page))
            {
                return;
            }

            var source = await PagePreview.ToImageAsync(pixels, decodedWidth, decodedHeight);
            if (generation != _previewGeneration || !ReferenceEquals(ViewModel.SelectedPage, page))
            {
                return;
            }

            PageImage.Source = source;
            ZoomImage.Source = source;
            PlaceCrop();
        }
        catch (Exception exception)
        {
            // Décodage plein écran impossible : repli sur l'aperçu basse définition déjà chargé.
            Log.Evt(LogEvents.PageDisplay, LogCategories.Ui, "repli").Warning(exception, "Aperçu de la page : décodage impossible, image réduite affichée");
            if (generation != _previewGeneration || !ReferenceEquals(ViewModel.SelectedPage, page))
            {
                return;
            }

            PageImage.Source = page.Image;
            ZoomImage.Source = page.Image;
            PlaceCrop();
        }
    }

    private void PlaceCrop()
    {
        var page = ViewModel.SelectedPage;
        if (page is null || page.PixelWidth < 1 || page.PixelHeight < 1)
        {
            return;
        }

        var landscape = (page.QuarterTurns & 1) == 1;
        var sheet = IsoA4.SheetPixels(landscape, PagePreview.MaxEdge);
        var image = IsoA4.ImageDisplay(page.PixelWidth, page.PixelHeight, page.DpiX, page.DpiY, PagePreview.MaxEdge);
        var turnedWidth = landscape ? page.PixelHeight : page.PixelWidth;
        _displayScale = sheet.Width / (double)Math.Max(1, turnedWidth);
        Sheet.Width = sheet.Width;
        Sheet.Height = sheet.Height;
        Sheet.Clip = new RectangleGeometry { Rect = new Rect(0, 0, sheet.Width, sheet.Height) };
        PlaceSpin(page, image.Width, image.Height, sheet.Width, sheet.Height);
        CropShape.Points = new PointCollection();
        CropShade.Data = null;
        HandleCanvas.Children.Clear();
        RotateHandle.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        DrawWords(page);
        ZoomHost.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private void PageList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _dragPage = e.Items.Count > 0 ? e.Items[0] as DocumentPage : null;
        _dragFrom = _dragPage is null ? -1 : ViewModel.Pages.IndexOf(_dragPage);
        // La liste retire puis réinsère la page : l'état intermédiaire n'est jamais écrit, le brouillon l'est au lâcher.
        ViewModel.BeginPageReorder();
    }

    /// <summary>
    /// Une ligne par glisser-déposer d'une page (au lâcher), avec les positions de départ et d'arrivée, sans contenu.
    /// INFO quand l'ordre du PDF change ; DEBUG si la page revient à sa place.
    /// </summary>
    private void PageList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        ViewModel.EndPageReorder();
        var page = _dragPage;
        var from = _dragFrom;
        _dragPage = null;
        _dragFrom = -1;
        if (page is null)
        {
            return;
        }

        var to = ViewModel.Pages.IndexOf(page);
        if (from < 0 || to < 0 || from == to)
        {
            Log.Evt(LogEvents.PageEdit, LogCategories.Usage, "ordre").Debug(
                "Glisser-déposer d'une page sans changement d'ordre ({Pages} page(s))", ViewModel.Pages.Count);
            return;
        }

        Log.Evt(LogEvents.PageEdit, LogCategories.Usage, "ordre").Information(
            "Page déplacée de la position {From} à la position {To} sur {Pages}", from + 1, to + 1, ViewModel.Pages.Count);
    }

    private void ZoomSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_zoomReady || Math.Abs(ViewModel.Zoom - e.NewValue) < 0.0001)
        {
            return;
        }

        // La ligne de journal (une par geste) est écrite par ScanViewModel.OnZoomChanged.
        ViewModel.Zoom = e.NewValue;
    }

    /// <summary>
    /// L'angle de la feuille est une transformation d'écran. Le bitmap n'est pas recalculé à chaque degré.
    /// </summary>
    private void PlaceSpin(DocumentPage page, double rawWidth, double rawHeight, double sheetWidth, double sheetHeight)
    {
        SpinHost.Width = rawWidth;
        SpinHost.Height = rawHeight;
        // Au centre de la feuille, comme dans le PDF (PdfPagePlacement.ContentBounds), même si l'image dépasse.
        Canvas.SetLeft(SpinHost, (sheetWidth - rawWidth) / 2);
        Canvas.SetTop(SpinHost, (sheetHeight - rawHeight) / 2);
        PageImage.Width = rawWidth;
        PageImage.Height = rawHeight;
        SpinHost.RenderTransformOrigin = new Point(0.5, 0.5);
        SpinHost.RenderTransform = PageSpin(page, sheetWidth, sheetHeight);
        var shift = ImageShift(page, sheetWidth, sheetHeight);
        SpinMove.RenderTransform = new TranslateTransform { X = shift.X, Y = shift.Y };
        ZoomSpin.Width = rawWidth;
        ZoomSpin.Height = rawHeight;
        ZoomImage.Width = rawWidth;
        ZoomImage.Height = rawHeight;
        ZoomSpin.RenderTransformOrigin = new Point(0.5, 0.5);
        ZoomSpin.RenderTransform = PageSpin(page, sheetWidth, sheetHeight);
        ZoomMove.RenderTransform = new TranslateTransform { X = shift.X, Y = shift.Y };
    }

    /// <summary>Déplacement du cadre depuis le point où le zoom a été réglé, en pixels d'écran.</summary>
    private static (double X, double Y) ImageShift(DocumentPage page, double width, double height)
    {
        return (page.ImageOffsetX * width, page.ImageOffsetY * height);
    }

    private static Transform PageSpin(DocumentPage page, double sheetWidth, double sheetHeight)
    {
        var angle = PageRotation.Combine(page.QuarterTurns, page.SkewDegrees);
        var scale = PageFrame.NormalizeZoom(page.Zoom);
        return new TransformGroup
        {
            Children =
            {
                new RotateTransform { Angle = angle },
                new ScaleTransform { ScaleX = scale, ScaleY = scale },
            },
        };
    }

    /// <summary>
    /// Le zoom et le quart de tour de la sélection sont une transformation d'écran.
    /// Le bitmap n'est pas recalculé à chaque cran du curseur.
    /// </summary>
    private void PlaceZoom(DocumentPage page, double displayWidth, double displayHeight, PageFrame frame)
    {
        if (!ReferenceEquals(ZoomImage.Source, PageImage.Source))
        {
            ZoomImage.Source = PageImage.Source;
        }

        if (displayWidth < 1 || displayHeight < 1 || !frame.ChangesPixels(page.FrameTurns, page.Zoom))
        {
            ZoomHost.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
            return;
        }

        ZoomHost.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        ZoomHost.Width = displayWidth;
        ZoomHost.Height = displayHeight;
        var rect = new Rect(frame.X * displayWidth, frame.Y * displayHeight, frame.Width * displayWidth, frame.Height * displayHeight);
        ZoomHost.Clip = new RectangleGeometry { Rect = rect };
        var scale = frame.ContentScale(displayWidth, displayHeight, page.FrameTurns, page.Zoom);
        var anchor = page.ContentAnchor;
        ZoomFrame.RenderTransformOrigin = new Point(anchor.X, anchor.Y);
        ZoomFrame.RenderTransform = new TransformGroup
        {
            Children =
            {
                new ScaleTransform { ScaleX = scale, ScaleY = scale },
                new RotateTransform { Angle = (page.FrameTurns & 3) * 90d },
            },
        };
    }

    private void Stage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var page = ViewModel.SelectedPage;
        if (page is null || ViewModel.IsBusy)
        {
            return;
        }

        var point = e.GetCurrentPoint(Stage).Position;
        if (e.GetCurrentPoint(Stage).Properties.IsMiddleButtonPressed)
        {
            return;
        }

        // Un seul glisser à la fois : un second contact pendant le geste est ignoré (comme la roue, revue n° 14, D-1).
        if (_mode == DragMode.Move)
        {
            return;
        }

        // Sans capture, le relâchement hors de la zone n'arriverait jamais ici : aucun geste n'est ouvert.
        if (!Stage.CapturePointer(e.Pointer))
        {
            return;
        }

        _mode = DragMode.Move;
        _stagePointerId = e.Pointer.PointerId;
        _viewX = point.X;
        _viewY = point.Y;
        // Brouillon écrit une fois, au relâchement (pas à chaque mouvement de l'image).
        ViewModel.BeginDraftGesture(DraftGesture.ImageDrag);
    }

    private void Stage_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_mode == DragMode.None || e.Pointer.PointerId != _stagePointerId || ViewModel.SelectedPage is null)
        {
            return;
        }

        var view = e.GetCurrentPoint(Stage).Position;
        if (e.GetCurrentPoint(Stage).Properties.IsLeftButtonPressed == false)
        {
            return;
        }

        var page = ViewModel.SelectedPage;
        var origin = Sheet.TransformToVisual(Stage).TransformPoint(new Point(0, 0));
        var far = Sheet.TransformToVisual(Stage).TransformPoint(new Point(Sheet.Width, Sheet.Height));
        var spanX = far.X - origin.X;
        var spanY = far.Y - origin.Y;
        if (Math.Abs(spanX) < 1 || Math.Abs(spanY) < 1)
        {
            return;
        }

        page.MoveImage((view.X - _viewX) / spanX, (view.Y - _viewY) / spanY);
        _viewX = view.X;
        _viewY = view.Y;
    }

    private void Stage_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        // Seul le contact qui a ouvert le glisser le ferme (relâchement, annulation ou perte de sa capture).
        if (_mode != DragMode.Move || e.Pointer.PointerId != _stagePointerId)
        {
            return;
        }

        var page = ViewModel.SelectedPage;
        _mode = DragMode.None;
        try
        {
            Stage.ReleasePointerCapture(e.Pointer);
            if (page is not null)
            {
                // Une ligne par geste (au relâchement), jamais une par mouvement de souris.
                Log.Evt(LogEvents.PageEdit, LogCategories.Usage, "deplacement").Debug(
                    "Image déplacée sur la page, décalage {OffsetX} x {OffsetY}",
                    page.ImageOffsetX.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                    page.ImageOffsetY.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        finally
        {
            // Une seule fermeture du geste (_mode déjà à None), quoi qu'il arrive.
            ViewModel.EndDraftGesture(DraftGesture.ImageDrag);
        }
    }

    private async void Recognize_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanRecognizeText)
        {
            return;
        }

        if (!PageOcr.LanguageReady())
        {
            // Une ligne par clic (action de l'utilisateur), sans chemin.
            Log.Evt(LogEvents.Ocr, LogCategories.Ocr, "absent")
                .Warning("Reconnaissance impossible : français Tesseract introuvable");
            ViewModel.Warning = "Le français Tesseract est introuvable. Le PDF sera enregistré sans texte.";
            return;
        }

        var message = new TextBlock
        {
            Text = "Lecture en cours…",
            TextWrapping = TextWrapping.Wrap,
        };
        var panel = new StackPanel { Spacing = 12, MinWidth = 260 };
        panel.Children.Add(new ProgressRing
        {
            IsActive = true,
            Width = 32,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        panel.Children.Add(message);

        var finished = false;
        var dialog = new ContentDialog
        {
            Title = "Reconnaissance du texte",
            Content = panel,
            XamlRoot = XamlRoot,
        };
        dialog.Closing += (_, args) =>
        {
            if (!finished)
            {
                args.Cancel = true;
            }
        };

        var shown = dialog.ShowAsync();
        try
        {
            var progress = new Progress<string>(text => message.Text = text);
            await ViewModel.RecognizeDocumentAsync(progress);
        }
        finally
        {
            finished = true;
            dialog.Hide();
        }

        try
        {
            await shown;
        }
        catch (Exception exception)
        {
            Log.Evt(LogEvents.Ocr, LogCategories.Ui, "dialogue").Debug(exception, "Fermeture de la fenêtre de reconnaissance");
        }
    }

    private void DrawWords(DocumentPage page)
    {
        WordCanvas.Children.Clear();
        WordCanvas.RenderTransform = null;
        var changes = page.Frame.ChangesPixels(page.FrameTurns, page.Zoom);
        var state = (page, changes, page.IsFullFrame, page.Words.Count);
        var stateChanged = _loggedWords != state;
        _loggedWords = state;
        if (changes || !page.IsFullFrame || page.Words.Count == 0)
        {
            if (stateChanged)
            {
                Log.Evt(LogEvents.PageDisplay, LogCategories.Ui, "surlignage-masque").Debug(
                    "Surlignages masqués : modifié {Changes}, plein {Full}, mots {Words}",
                    changes,
                    page.IsFullFrame,
                    page.Words.Count);
            }

            return;
        }

        if (stateChanged)
        {
            Log.Evt(LogEvents.PageDisplay, LogCategories.Ui, "surlignage").Debug("Surlignages : {Count} mot(s) dessinés", page.Words.Count);
        }

        var sheet = IsoA4.SheetPixels((page.QuarterTurns & 1) == 1, PagePreview.MaxEdge);
        var image = IsoA4.ImageDisplay(page.PixelWidth, page.PixelHeight, page.DpiX, page.DpiY, PagePreview.MaxEdge);
        var visualWidth = (page.QuarterTurns & 1) == 1 ? image.Height : image.Width;
        var visualHeight = (page.QuarterTurns & 1) == 1 ? image.Width : image.Height;
        var originX = (sheet.Width - visualWidth) / 2d;
        var originY = (sheet.Height - visualHeight) / 2d;
        var shift = ImageShift(page, sheet.Width, sheet.Height);
        WordCanvas.RenderTransform = new TranslateTransform { X = shift.X, Y = shift.Y };
        foreach (var word in page.Words)
        {
            var mark = new Rectangle
            {
                Width = Math.Max(1, word.Width * visualWidth),
                Height = Math.Max(1, word.Height * visualHeight),
                Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(70, 255, 214, 80)),
            };
            Canvas.SetLeft(mark, originX + (word.X * visualWidth));
            Canvas.SetTop(mark, originY + (word.Y * visualHeight));
            WordCanvas.Children.Add(mark);
        }
    }
}
