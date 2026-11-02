using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using XtremScan.Scanning;

namespace XtremScan.ViewModels;

public partial class DocumentPage : ObservableObject
{
    public required string JpegPath { get; init; }

    public required int PixelWidth { get; init; }

    public required int PixelHeight { get; init; }

    public required int DpiX { get; init; }

    public required int DpiY { get; init; }

    public required ImageSource Image { get; init; }

    [ObservableProperty]
    public partial ImageSource? Thumbnail { get; set; }

    [ObservableProperty]
    public partial int QuarterTurns { get; set; }

    [ObservableProperty]
    public partial int CropX { get; set; }

    [ObservableProperty]
    public partial int CropY { get; set; }

    [ObservableProperty]
    public partial int CropWidth { get; set; }

    [ObservableProperty]
    public partial int CropHeight { get; set; }

    [ObservableProperty]
    public partial double SkewDegrees { get; set; }

    // Exception à la conversion en propriétés partielles (Q10, réponse de l'utilisateur du 2026-11-01 « Garder les 4 champs ») :
    // SetFrame écrit les quatre champs directement pour ne lever qu'une notification (FrameX). Une propriété partielle
    // n'expose pas de champ : ces quatre-là restent des champs (4 avertissements MVVMTK0045 attendus).
    [ObservableProperty]
    private double frameX;

    [ObservableProperty]
    private double frameY;

    [ObservableProperty]
    private double frameWidth = 1;

    [ObservableProperty]
    private double frameHeight = 1;

    [ObservableProperty]
    public partial double Zoom { get; set; } = 1;

    [ObservableProperty]
    public partial int FrameTurns { get; set; }

    /// <summary>Point de la feuille autour duquel le zoom et le quart de tour restent fixes quand on déplace la sélection.</summary>
    public double AnchorX { get; set; } = double.NaN;

    public double AnchorY { get; set; } = double.NaN;

    /// <summary>Déplacement de l'image sur la page, en fraction de feuille. Peut sortir de la page.</summary>
    public double ImageOffsetX { get; set; }

    public double ImageOffsetY { get; set; }

    public void MoveImage(double dx, double dy)
    {
        ImageOffsetX = Math.Clamp(ImageOffsetX + dx, -2, 2);
        ImageOffsetY = Math.Clamp(ImageOffsetY + dy, -2, 2);
        OnPropertyChanged(nameof(ImageOffsetX));
    }

    public (double X, double Y) ContentAnchor
    {
        get
        {
            if (double.IsNaN(AnchorX) || double.IsNaN(AnchorY))
            {
                return Frame.Center;
            }

            return (AnchorX, AnchorY);
        }
    }

    public void PinContentAnchor()
    {
        var center = Frame.Center;
        AnchorX = center.X;
        AnchorY = center.Y;
    }

    [ObservableProperty]
    public partial int WordCount { get; set; }

    public IReadOnlyList<OcrWordBox> Words { get; private set; } = [];

    public IReadOnlyList<PdfTextRun> Runs { get; private set; } = [];

    public bool IsFullCrop => CropX == 0 && CropY == 0 && CropWidth == PixelWidth && CropHeight == PixelHeight;

    public PageFrame Frame => PageFrame.Normalize(FrameX, FrameY, FrameWidth, FrameHeight);

    public bool IsFullFrame => new PageFrame(FrameX, FrameY, FrameWidth, FrameHeight).IsFull;

    public void SetFrame(double x, double y, double width, double height)
    {
        var frame = PageFrame.Normalize(x, y, width, height);
#pragma warning disable MVVMTK0034
        frameX = frame.X;
        frameY = frame.Y;
        frameWidth = frame.Width;
        frameHeight = frame.Height;
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(FrameX));
    }

    public void SetOcr(OcrPage? page)
    {
        Words = page?.Boxes ?? [];
        Runs = page?.Runs ?? [];
        WordCount = Words.Count;
    }
}