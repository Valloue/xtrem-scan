using System.Text.Json;
using Xtrem.Logging;
using XtremScan.Scanning;
using XtremScan.Services;

namespace XtremScan.Services;

public sealed class DraftPage
{
    public string File { get; set; } = "";

    public int PixelWidth { get; set; }

    public int PixelHeight { get; set; }

    public int DpiX { get; set; }

    public int DpiY { get; set; }

    public int CropX { get; set; }

    public int CropY { get; set; }

    public int CropWidth { get; set; }

    public int CropHeight { get; set; }

    public int QuarterTurns { get; set; }

    public double SkewDegrees { get; set; }

    public double FrameX { get; set; }

    public double FrameY { get; set; }

    public double FrameWidth { get; set; }

    public double FrameHeight { get; set; }

    public double Zoom { get; set; }

    public int FrameTurns { get; set; }

    public double? AnchorX { get; set; }

    public double? AnchorY { get; set; }

    public double ImageOffsetX { get; set; }

    public double ImageOffsetY { get; set; }
}

/// <summary>
/// Brouillon PDF sur le disque, jusqu'à Nouveau document.
/// </summary>
public static class DraftStore
{
    private static string FilePath => Path.Combine(AppPaths.Document, "session.json");

    /// <summary>
    /// Relit le brouillon. <paramref name="corrected"/> est vrai si une valeur hors limites a été remplacée : l'appelant
    /// réécrit alors le brouillon une fois (revue n° 15, R-1), sinon le même WARN `corrige` revient à chaque lancement.
    /// </summary>
    public static IReadOnlyList<DraftPage> Load(out bool corrected)
    {
        corrected = false;
        try
        {
            if (!File.Exists(FilePath))
            {
                AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "absent").Debug("Brouillon : aucun fichier de session");
                return [];
            }

            var pages = JsonSerializer.Deserialize<List<DraftPage>>(File.ReadAllText(FilePath)) ?? [];

            // Une page ne cite qu'un nom de fichier seul, comme l'écrit PersistDraft (T-APP-DRAFT-NOM) : un session.json
            // modifié ne peut pas désigner un fichier hors de document\ que « Retirer la page » ou « Nouveau document »
            // supprimerait ensuite. Page refusée = jamais chargée, son fichier jamais touché ; le brouillon est réécrit
            // une fois sans elle (corrected), donc un seul WARN. Ni nom ni chemin au journal : le nombre seulement.
            var refused = pages.Count(page => !string.IsNullOrWhiteSpace(page.File) && !IsPlainFileName(page.File));
            if (refused > 0)
            {
                AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Security, "refuse").Warning(
                    "Brouillon : {Refused} page(s) refusée(s), leur fichier n'est pas un nom seul (dossier, lecteur ou « .. ») ; fichier jamais touché",
                    refused);
                corrected = true;
            }

            var kept = pages.Where(page => IsPlainFileName(page.File) && File.Exists(Path.Combine(AppPaths.Document, page.File))).ToList();
            var fields = new SortedSet<string>(StringComparer.Ordinal);
            var fixedPages = kept.Count(page => Sanitize(page, fields));
            if (fixedPages > 0)
            {
                // Noms des champs seulement, jamais les valeurs (une valeur absurde peut faire des centaines de chiffres).
                AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "corrige").Warning(
                    "Brouillon : valeurs hors limites remplacées sur {Pages} page(s) ({Fields})", fixedPages, string.Join(", ", fields));
                corrected = true;
            }

            AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "charge").Information("Brouillon chargé : {Count} page(s) sur {Total}", kept.Count, pages.Count);
            return kept;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "illisible").Warning(exception, "Brouillon illisible");
            return [];
        }
    }

    /// <summary>
    /// Vrai si <paramref name="file"/> est un nom de fichier seul, tel que l'écrit le brouillon : ni dossier (<c>\</c>,
    /// <c>/</c>), ni lecteur ou flux (<c>:</c>), ni <c>.</c> / <c>..</c>, ni caractère interdit dans un nom de fichier.
    /// </summary>
    internal static bool IsPlainFileName(string? file) =>
        !string.IsNullOrWhiteSpace(file)
        && file is not "." and not ".."
        && file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && string.Equals(Path.GetFileName(file), file, StringComparison.Ordinal);

    /// <summary>
    /// Ramène dans des limites sûres les valeurs d'une page relue (fichier modifié à la main, abîmé, ancienne version).
    /// Les valeurs déjà valides ne bougent pas, et les « 0 » des anciens brouillons (recadrage, cadre, zoom absents)
    /// restent traités par <c>ScanViewModel.LoadDraft</c> comme avant. Vrai si une valeur a été remplacée.
    /// </summary>
    internal static bool Sanitize(DraftPage page, ISet<string> fields) =>
        Sanitize(page, fields, TryReadHeader(page.File));

    /// <summary>
    /// Même contrôle, avec l'en-tête du JPEG déjà lu (<paramref name="header"/>, null s'il est illisible) : tests sans disque.
    /// </summary>
    internal static bool Sanitize(DraftPage page, ISet<string> fields, JpegPicture? header)
    {
        var changed = false;

        void Mark(string name)
        {
            fields.Add(name);
            changed = true;
        }

        // Taille : celle de l'en-tête du JPEG fait foi (lue sans décoder, comme à l'ajout d'une page). Une taille fausse
        // (« 2 000 000 000 ») ferait passer un recadrage qui sort de l'image réelle (revue n° 14, R-3). En-tête illisible :
        // la taille du brouillon reste, LoadDraft garde au moins 1 pixel.
        if (header is not null && header.Width > 0 && header.Height > 0
            && (page.PixelWidth != header.Width || page.PixelHeight != header.Height))
        {
            page.PixelWidth = header.Width;
            page.PixelHeight = header.Height;
            Mark("Pixels");
        }

        if (page.DpiX <= 0 || page.DpiY <= 0)
        {
            // Dpi de l'en-tête du JPEG, sinon 72 (même repli que ScanExporter).
            var picture = header;
            if (page.DpiX <= 0)
            {
                page.DpiX = picture?.DpiX is > 0 ? picture.DpiX.Value : 72;
            }

            if (page.DpiY <= 0)
            {
                page.DpiY = picture?.DpiY is > 0 ? picture.DpiY.Value : 72;
            }

            Mark("Dpi");
        }

        // Recadrage : 0 en largeur ou hauteur = image entière (ancien brouillon) ; sinon il doit tenir dans l'image.
        var width = Math.Max(1, page.PixelWidth);
        var height = Math.Max(1, page.PixelHeight);
        if (page.CropWidth != 0 || page.CropHeight != 0 || page.CropX != 0 || page.CropY != 0)
        {
            var cropOk = page.CropX >= 0 && page.CropY >= 0 && page.CropWidth >= 1 && page.CropHeight >= 1
                && (long)page.CropX + page.CropWidth <= width && (long)page.CropY + page.CropHeight <= height;
            if (!cropOk)
            {
                page.CropX = 0;
                page.CropY = 0;
                page.CropWidth = width;
                page.CropHeight = height;
                Mark("Crop");
            }
        }

        if (page.QuarterTurns is < 0 or > 3)
        {
            page.QuarterTurns &= 3;
            Mark("QuarterTurns");
        }

        if (page.FrameTurns is < 0 or > 3)
        {
            page.FrameTurns &= 3;
            Mark("FrameTurns");
        }

        // Inclinaison : un angle hors d'un tour est ramené au même angle modulo 360° (rotation identique).
        if (!double.IsFinite(page.SkewDegrees))
        {
            page.SkewDegrees = 0;
            Mark("SkewDegrees");
        }
        else if (Math.Abs(page.SkewDegrees) > 360)
        {
            page.SkewDegrees = Math.IEEERemainder(page.SkewDegrees, 360);
            Mark("SkewDegrees");
        }

        // Zoom : même règle que le curseur (PageFrame.NormalizeZoom) ; 0 (ancien brouillon) reste « 100 % » dans LoadDraft.
        if (!double.IsFinite(page.Zoom))
        {
            page.Zoom = 1;
            Mark("Zoom");
        }
        else if (page.Zoom >= 0.05 && PageFrame.NormalizeZoom(page.Zoom) != page.Zoom)
        {
            page.Zoom = PageFrame.NormalizeZoom(page.Zoom);
            Mark("Zoom");
        }

        // Cadre : 0 en largeur ou hauteur = cadre plein (ancien brouillon) ; sinon les mêmes bornes que SetFrame.
        if (!double.IsFinite(page.FrameX) || !double.IsFinite(page.FrameY)
            || !double.IsFinite(page.FrameWidth) || !double.IsFinite(page.FrameHeight))
        {
            page.FrameX = 0;
            page.FrameY = 0;
            page.FrameWidth = 1;
            page.FrameHeight = 1;
            Mark("Frame");
        }
        else if (page.FrameWidth > 0 && page.FrameHeight > 0)
        {
            var frame = PageFrame.Normalize(page.FrameX, page.FrameY, page.FrameWidth, page.FrameHeight);
            if (frame.X != page.FrameX || frame.Y != page.FrameY || frame.Width != page.FrameWidth || frame.Height != page.FrameHeight)
            {
                page.FrameX = frame.X;
                page.FrameY = frame.Y;
                page.FrameWidth = frame.Width;
                page.FrameHeight = frame.Height;
                Mark("Frame");
            }
        }

        // Décalage de l'image : mêmes bornes que DocumentPage.MoveImage (-2 à 2).
        var offsetX = double.IsFinite(page.ImageOffsetX) ? Math.Clamp(page.ImageOffsetX, -2, 2) : 0;
        var offsetY = double.IsFinite(page.ImageOffsetY) ? Math.Clamp(page.ImageOffsetY, -2, 2) : 0;
        if (offsetX != page.ImageOffsetX || offsetY != page.ImageOffsetY)
        {
            page.ImageOffsetX = offsetX;
            page.ImageOffsetY = offsetY;
            Mark("ImageOffset");
        }

        // Ancre : non finie → recalculée au chargement (PinContentAnchor).
        if (page.AnchorX is { } ax && !double.IsFinite(ax) || page.AnchorY is { } ay && !double.IsFinite(ay))
        {
            page.AnchorX = null;
            page.AnchorY = null;
            Mark("Anchor");
        }

        return changed;
    }

    private static JpegPicture? TryReadHeader(string file)
    {
        try
        {
            return JpegPicture.Read(Path.Combine(AppPaths.Document, file));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "entete-illisible")
                .Debug("Brouillon : en-tête JPEG d'une page illisible ({Type})", exception.GetType().Name);
            return null;
        }
    }

    public static void Save(IReadOnlyList<DraftPage> pages)
    {
        Directory.CreateDirectory(AppPaths.Document);
        var json = JsonSerializer.Serialize(pages, new JsonSerializerOptions { WriteIndented = true });
        var temporary = FilePath + ".tmp";
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Écriture refusée (session.json en lecture seule, disque plein…) : pas de .tmp laissé ; l'appelant journalise
            // l'échec et prévient l'utilisateur (tests n° 8, R-1).
            DeleteTemporary(temporary);
            throw;
        }

        AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "ecrit").Debug("Brouillon enregistré : {Count} page(s)", pages.Count);
    }

    public static void Delete()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
                AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "supprime").Debug("Brouillon supprimé");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "echec")
                .Warning(exception, "Brouillon impossible à supprimer");
        }
    }

    private static void DeleteTemporary(string temporary)
    {
        try
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.For(nameof(DraftStore)).Evt(LogEvents.Draft, LogCategories.Document, "tmp-garde")
                .Debug("Brouillon : fichier temporaire impossible à retirer ({Type})", exception.GetType().Name);
        }
    }
}
