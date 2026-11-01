namespace Xtrem.Logging;

/// <summary>Emplacements normalisés (rule stockage-local) : <c>%LOCALAPPDATA%\Xtrem\{App}</c>.</summary>
public static class LogPaths
{
    public const string TextFilePattern = "log-.txt";
    public const string ClefFilePattern = "log-.clef";

    public static string Root(string appName) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Xtrem", appName);

    public static string Logs(string appName) => Path.Combine(Root(appName), "logs");
}
