namespace XtremScan.Scanning;

public static class ScanFormats
{
    public const string Jpeg = "image/jpeg";

    public const string Pdf = "application/pdf";

    public const string Png = "image/png";

    public const string Tiff = "image/tiff";

    public const string WiaJpeg = "{B96B3CAE-0728-11D3-9D7B-0000F81EF32E}";

    public const string WiaPng = "{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}";

    public const string WiaTiff = "{B96B3CB1-0728-11D3-9D7B-0000F81EF32E}";

    public static ScanFormat JpegFormat { get; } = new() { Id = Jpeg, Label = "JPEG", Extension = ".jpg" };

    public static ScanFormat PdfFormat { get; } = new() { Id = Pdf, Label = "PDF", Extension = ".pdf" };

    public static ScanFormat PngFormat { get; } = new() { Id = Png, Label = "PNG", Extension = ".png" };

    public static ScanFormat TiffFormat { get; } = new() { Id = Tiff, Label = "TIFF", Extension = ".tif" };

    public static IReadOnlyList<ScanFormat> Brother { get; } = [JpegFormat, PdfFormat, PngFormat, TiffFormat];

    /// <summary>
    /// Identifiant WIA d'un format générique de l'app. WIA ne connaît que ses GUID : demandé tel quel, « image/jpeg »
    /// n'était jamais reconnu et le pilote livrait son premier format (BMP), refusé ensuite par le document PDF.
    /// Un identifiant du pilote est rendu inchangé. Le PDF part d'un JPEG.
    /// </summary>
    public static string? ToWia(string? formatId) => formatId switch
    {
        Jpeg or Pdf => WiaJpeg,
        Png => WiaPng,
        Tiff => WiaTiff,
        _ => formatId,
    };

    public static bool IsDerived(string? formatId)
    {
        return formatId is Pdf or Png or Tiff;
    }
}
