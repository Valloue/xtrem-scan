using XtremScan.Services;

namespace XtremScan.Scanning;

public enum ScanSourceKind
{
    Flatbed,
    Feeder,
    Duplex,
}

public sealed class ScannerDevice
{
    public required string Id { get; init; }

    public required string Name { get; init; }
}

public sealed class ResolutionAxis
{
    public int Minimum { get; init; }

    public int Maximum { get; init; }

    public int Step { get; init; } = 1;

    /// <summary>Valeurs discrètes. Null si la plage est trop fine pour une liste : le pas reste valable.</summary>
    public IReadOnlyList<int>? Values { get; init; }

    public bool Contains(int dpi)
    {
        if (Values is not null)
        {
            return Values.Contains(dpi);
        }

        if (dpi < Minimum || dpi > Maximum)
        {
            return false;
        }

        var step = Step < 1 ? 1 : Step;
        return (dpi - Minimum) % step == 0;
    }

    public int Snap(int dpi)
    {
        if (Values is { Count: > 0 })
        {
            return Values.OrderBy(value => Math.Abs(value - dpi)).First();
        }

        return ResolutionMath.SnapToStep(dpi, Minimum, Maximum, Step);
    }
}

public sealed class NamedValue
{
    public required int Value { get; init; }

    public required string Label { get; init; }
}

public sealed class ScanFormat
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public required string Extension { get; init; }
}

public sealed class ScanSourceCapabilities
{
    public required ScanSourceKind Kind { get; init; }

    public required string Label { get; init; }

    public required ResolutionAxis Horizontal { get; init; }

    public required ResolutionAxis Vertical { get; init; }

    public int? OpticalX { get; init; }

    public int? OpticalY { get; init; }

    /// <summary>Plafond du mode gris quand il est plus bas que la couleur. Null : mêmes axes.</summary>
    public ResolutionAxis? GrayscaleHorizontal { get; init; }

    public ResolutionAxis? GrayscaleVertical { get; init; }

    public required IReadOnlyList<NamedValue> ColorModes { get; init; }

    public required IReadOnlyList<NamedValue> BitDepths { get; init; }

    public required IReadOnlyList<ScanFormat> Formats { get; init; }

    /// <summary>Voie haute résolution momentanément muette : les résolutions restent proposées. Null : tout est disponible.</summary>
    public ScanOutage? Outage { get; init; }
}

/// <summary>
/// La voie haute résolution (port Brother) ne répond pas pour l'instant.
/// </summary>
/// <param name="ListKept">Vrai : la liste est celle déjà annoncée par l'appareil. Faux : il n'a encore jamais répondu, seule celle de Windows est connue.</param>
/// <param name="WindowsMaxX">Maximum horizontal que le pilote Windows sait faire en attendant.</param>
/// <param name="WindowsMaxY">Maximum vertical que le pilote Windows sait faire en attendant.</param>
/// <param name="Cause">Cause relevée : une des constantes de <see cref="ScannerSilentException"/>.</param>
public sealed record ScanOutage(bool ListKept, int WindowsMaxX, int WindowsMaxY, string? Cause = null)
{
    /// <summary>Phrase affichée tant que la voie ne répond pas.</summary>
    public string Message => Problem + (ListKept
        ? " En attendant, seuls les scans jusqu'à " + WindowsMaxX + " × " + WindowsMaxY + " dpi fonctionnent. "
        : " Seules les résolutions de Windows, jusqu'à " + WindowsMaxX + " × " + WindowsMaxY + " dpi, sont proposées pour l'instant. ")
        + Remedy;

    /// <summary>Phrase affichée quand la résolution demandée dépasse ce que le pilote Windows sait faire.</summary>
    public string RefusedMessage =>
        Problem + " Rien n'a été scanné : en attendant, Windows ne va que jusqu'à " + WindowsMaxX + " × " + WindowsMaxY + " dpi. " + Remedy;

    private string Problem => Cause switch
    {
        ScannerSilentException.Busy => "Le scanner est occupé, peut-être par un autre ordinateur.",
        ScannerSilentException.Unreachable => "Le scanner ne répond pas sur le réseau.",
        _ => "Le scanner ne répond pas sur sa voie haute résolution.",
    };

    private string Remedy => Cause switch
    {
        ScannerSilentException.Busy => "Clique sur Actualiser dans un moment. S'il reste occupé, éteins-le puis rallume-le.",
        ScannerSilentException.Unreachable => "Vérifie qu'il est allumé et connecté, puis clique sur Actualiser.",
        _ => "Éteins puis rallume le scanner, puis clique sur Actualiser.",
    };
}

/// <summary>Étape visible d'une acquisition.</summary>
public enum ScanStage
{
    /// <summary>Le scanner finit la page précédente : il ne répond qu'une dizaine de secondes après.</summary>
    WaitingForScanner,

    Scanning,
}

public sealed record ScanRequest
{
    public required string DeviceId { get; init; }

    public required ScanSourceKind Source { get; init; }

    public required int DpiX { get; init; }

    public required int DpiY { get; init; }

    public int? ColorMode { get; init; }

    public int? BitDepth { get; init; }

    public string? FormatId { get; init; }

    public required string OutputDirectory { get; init; }

    public bool Preview { get; init; }

    public IProgress<int>? Progress { get; init; }

    public IProgress<ScanStage>? Stage { get; init; }
}

public sealed record ScanResult
{
    public required string FilePath { get; init; }

    public int RequestedDpiX { get; init; }

    public int RequestedDpiY { get; init; }

    public int? FileDpi { get; init; }

    /// <summary>Image affichable quand le fichier enregistré est un PDF.</summary>
    public string? DisplayPath { get; init; }

    /// <summary>Non null : la voie haute résolution est restée muette, le pilote Windows a fait le scan à la même résolution.</summary>
    public ScanOutage? Outage { get; init; }
}
