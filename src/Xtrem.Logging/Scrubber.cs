using System.Text.RegularExpressions;
using Serilog.Events;
using Serilog.Formatting;

namespace Xtrem.Logging;

/// <summary>
/// Retire de tout texte écrit : la racine des sources (→ <c>&lt;src&gt;</c>), le segment utilisateur des chemins,
/// les valeurs de secrets (<c>token=…</c>, <c>Bearer …</c>) et les e-mails. S'applique au rendu final :
/// message, propriétés et exceptions (stack traces comprises).
/// </summary>
public sealed class Scrubber
{
    // Une ou deux antislashs : texte brut, ou JSON déjà échappé (C:\\Users\\nom).
    private static readonly Regex UserPath = new(
        @"[A-Za-z]:(?:\\\\|\\)users(?:\\\\|\\)[^\\""\s]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SecretPair = new(
        @"(?<name>password|passwd|pwd|secret|token|api[_-]?key|authorization)(?<sep>\\?""?\s*[=:]\s*\\?""?)(?<value>[^\s""\\,;&}]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BearerToken = new(
        @"Bearer\s+[A-Za-z0-9._~+/=-]{8,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string[] _sourceRoots;

    public Scrubber(string? sourceRoot)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(sourceRoot))
        {
            var trimmed = sourceRoot.TrimEnd('\\', '/');
            roots.Add(trimmed);
            roots.Add(trimmed.Replace("\\", "\\\\", StringComparison.Ordinal)); // forme JSON échappée
        }

        _sourceRoots = roots.ToArray();
    }

    public string Scrub(string text)
    {
        foreach (var root in _sourceRoots)
            text = text.Replace(root, "<src>", StringComparison.OrdinalIgnoreCase);

        text = UserPath.Replace(text, "%USERPROFILE%");
        text = SecretPair.Replace(text, "${name}${sep}***");
        text = BearerToken.Replace(text, "Bearer ***");
        text = Email.Replace(text, "<email>");
        return text;
    }
}

/// <summary>Enveloppe un formateur et applique <see cref="Scrubber"/> au texte produit.</summary>
public sealed class ScrubbingTextFormatter : ITextFormatter
{
    private readonly ITextFormatter _inner;
    private readonly Scrubber _scrubber;

    public ScrubbingTextFormatter(ITextFormatter inner, Scrubber scrubber)
    {
        _inner = inner;
        _scrubber = scrubber;
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        var buffer = new StringWriter();
        _inner.Format(logEvent, buffer);
        output.Write(_scrubber.Scrub(buffer.ToString()));
    }
}
