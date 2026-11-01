using System.Reflection;

namespace Xtrem.Logging;

/// <summary>
/// Identité exacte du build : version, commit, arbre modifié ou non, date UTC.
/// <c>Dirty</c> et <c>BuiltUtc</c> viennent de <c>Xtrem.Logging.targets</c> (« unknown » si l'app ne l'importe pas).
/// </summary>
public sealed record BuildInfo(string Version, string Commit, string Dirty, string BuiltUtc, string Channel)
{
    public static BuildInfo Read(string? channelOverride)
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(BuildInfo).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";

        var plus = info.IndexOf('+', StringComparison.Ordinal);
        var version = plus < 0 ? info : info[..plus];
        var commit = plus < 0 ? "" : info[(plus + 1)..];
        var channel = channelOverride ?? (version.Contains('-', StringComparison.Ordinal) ? "dev" : "stable");

        string Meta(string key) =>
            assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == key)?.Value ?? "unknown";

        return new BuildInfo(version, commit, Meta("Xtrem.BuildDirty"), Meta("Xtrem.BuildDateUtc"), channel);
    }
}
