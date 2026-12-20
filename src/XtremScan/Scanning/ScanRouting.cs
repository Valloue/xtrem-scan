namespace XtremScan.Scanning;

/// <summary>
/// Choix de la voie d'un scan réseau Brother : la voie Windows (WIA, plafonnée) ou la voie haute résolution (port Brother).
/// Aucune des deux ne change la résolution demandée (D-SCAN-NATIVE) : une voie qui ne l'accepte pas exactement est écartée.
/// </summary>
public static class ScanRouting
{
    /// <summary>Plancher de l'aperçu : en dessous, la page n'est plus lisible à l'écran (certains pilotes descendent à 25 dpi).</summary>
    public const int PreviewFloorDpi = 100;

    /// <summary>
    /// Vrai si WIA exécute exactement cette demande : source présente, résolution et mode couleur dans la liste du pilote.
    /// </summary>
    public static bool WiaCanRun(IReadOnlyList<ScanSourceCapabilities> wia, ScanSourceKind source, int dpiX, int dpiY, int? colorMode)
    {
        var match = wia.FirstOrDefault(item => item.Kind == source);
        return match is not null
            && match.Horizontal.Contains(dpiX)
            && match.Vertical.Contains(dpiY)
            && (colorMode is null || match.ColorModes.Count == 0 || match.ColorModes.Any(mode => mode.Value == colorMode));
    }

    /// <summary>Vrai si la voie Brother va plus haut que WIA sans baisser un axe (D-SCAN-BROTHER).</summary>
    public static bool GoesHigher(BrotherProfile profile, IReadOnlyList<ScanSourceCapabilities> wia)
    {
        var wiaX = wia.Count == 0 ? 0 : wia.Max(source => source.Horizontal.Maximum);
        var wiaY = wia.Count == 0 ? 0 : wia.Max(source => source.Vertical.Maximum);
        return (profile.MaxX > wiaX || profile.MaxY > wiaY)
            && profile.MaxX >= wiaX
            && profile.MaxY >= wiaY;
    }

    /// <summary>
    /// Résolution de l'aperçu : la plus basse que la source accepte à partir de <see cref="PreviewFloorDpi"/>, sinon son
    /// maximum. Indépendante de la résolution choisie pour le scan.
    /// </summary>
    public static int PreviewDpi(ResolutionAxis axis)
    {
        if (axis.Values is { Count: > 0 } values)
        {
            var readable = values.Where(value => value >= PreviewFloorDpi).DefaultIfEmpty(0).Min();
            return readable > 0 ? readable : values.Max();
        }

        if (axis.Maximum <= PreviewFloorDpi)
        {
            return axis.Maximum;
        }

        var step = Math.Max(1, axis.Step);
        var steps = Math.Max(0, (PreviewFloorDpi - axis.Minimum + step - 1) / step);
        return Math.Min(axis.Maximum, axis.Minimum + (steps * step));
    }
}
